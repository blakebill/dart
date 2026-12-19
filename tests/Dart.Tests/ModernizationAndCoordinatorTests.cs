using System.Net;
using System.Net.Sockets;
using System.Text;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.SystemIntegration;
using Xunit;

namespace Dart.Tests;

public sealed class ModernizationAndCoordinatorTests
{
    [Fact]
    public async Task OperationCoordinator_RunLatestAsync_CancelsSupersededOperationAndCompletesLatest()
    {
        using var coord = new OperationCoordinator();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstObservedCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstTask = coord.RunLatestAsync("routing", async ct =>
        {
            firstEntered.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return "first";
            }
            catch (OperationCanceledException)
            {
                firstObservedCancel.TrySetResult();
                throw;
            }
        });

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var secondTask = coord.RunLatestAsync("routing", async ct =>
        {
            await Task.Delay(20, ct);
            return "second";
        });

        await firstObservedCancel.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<OperationSupersededException>(() => firstTask);
        Assert.Equal("second", await secondTask);
    }

    [Fact]
    public async Task OperationCoordinator_RunExclusiveAsync_SerializesSameLane()
    {
        using var coord = new OperationCoordinator();
        var active = 0;
        var maxConcurrent = 0;
        var completed = 0;

        var tasks = Enumerable.Range(0, 6).Select(_ => coord.RunExclusiveAsync("lifecycle", async ct =>
        {
            var cur = Interlocked.Increment(ref active);
            int prevMax;
            do
            {
                prevMax = Volatile.Read(ref maxConcurrent);
            } while (cur > prevMax && Interlocked.CompareExchange(ref maxConcurrent, cur, prevMax) != prevMax);

            await Task.Delay(25, ct);
            Interlocked.Decrement(ref active);
            Interlocked.Increment(ref completed);
        })).ToArray();

        await Task.WhenAll(tasks);
        Assert.Equal(1, maxConcurrent);
        Assert.Equal(6, completed);
    }

    [Fact]
    public async Task OperationCoordinator_DistinctLanes_RunConcurrently()
    {
        using var coord = new OperationCoordinator();
        var laneAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLaneA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var laneATask = coord.RunExclusiveAsync("probe", async ct =>
        {
            laneAEntered.TrySetResult();
            await releaseLaneA.Task.WaitAsync(ct);
        });

        await laneAEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(coord.IsLaneBusy("probe"));
        Assert.False(coord.IsLaneBusy("routing"));

        var routingResult = await coord.RunLatestAsync("routing", _ => Task.FromResult(42));
        Assert.Equal(42, routingResult);

        releaseLaneA.TrySetResult();
        await laneATask;
        Assert.False(coord.IsLaneBusy("probe"));
    }

    [Fact]
    public async Task OperationCoordinator_AcquireExclusiveGuardAndShutdown_WorkAsExpected()
    {
        using var coord = new OperationCoordinator();
        using (var guard = await coord.AcquireExclusiveGuardAsync("lifecycle"))
        {
            Assert.NotNull(guard);
            Assert.True(coord.IsLaneBusy("lifecycle"));
            Assert.False(coord.ShutdownToken.IsCancellationRequested);
        }
        Assert.False(coord.IsLaneBusy("lifecycle"));

        var runningEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runningTask = coord.RunLatestAsync("probe", async ct =>
        {
            runningEntered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        });

        await runningEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await coord.BeginShutdownAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runningTask);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coord.RunExclusiveAsync("lifecycle", _ => Task.CompletedTask));
    }

    [Theory]
    [InlineData("""{"up":1024,"down":2048}""", true, 1024, 2048)]
    [InlineData("""  {"down":9876543210,"up":1234567890,"extra":{"nested":1}}  """, true, 1234567890, 9876543210)]
    [InlineData("""{"up":0,"down":0}""", true, 0, 0)]
    [InlineData("""{"Up":11,"Down":22}""", true, 11, 22)]
    [InlineData("", false, 0, 0)]
    [InlineData("   \r\n", false, 0, 0)]
    [InlineData("[]", false, 0, 0)]
    [InlineData("{}", false, 0, 0)]
    [InlineData("""{"up":"bad"}""", false, 0, 0)]
    [InlineData("""{"up":123""", false, 0, 0)]
    public void ClashApiClient_TryParseTrafficLine_ParsesZeroAllocUtf8(
        string json, bool expectedOk, long expectedUp, long expectedDown)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var ok = ClashApiClient.TryParseTrafficLine(bytes, out var up, out var down);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(expectedUp, up);
            Assert.Equal(expectedDown, down);
        }
    }

    [Fact]
    public void CoreManager_StripAnsi_FastPathsPlainStringsAndStripsEscapes()
    {
        var plain = "time=\"2026-01-01T00:00:00Z\" level=info msg=\"Start initial compatible provider\"";
        var strippedPlain = CoreManager.StripAnsi(plain);
        Assert.Same(plain, strippedPlain);

        var colored = "\x1b[32mINFO\x1b[0m [TCP] connected to example.com:443";
        Assert.Equal("INFO [TCP] connected to example.com:443", CoreManager.StripAnsi(colored));
    }

    [Fact]
    public void GeneratedComInterfaces_ShellFileDialogAndTaskScheduler_OperateCleanly()
    {
        var filters = new (string Name, string Spec)[]
        {
            ("YAML Profiles", "*.yaml;*.yml"),
            ("All Files", "*.*")
        };

        Assert.True(ShellFileDialogCom.ProbeDialogConfiguration(
            isSave: false,
            suggestedFileName: "profile.yaml",
            defaultExtension: "yaml",
            filters: filters));

        Assert.True(ShellFileDialogCom.ProbeDialogConfiguration(
            isSave: true,
            suggestedFileName: "backup.dartbackup",
            defaultExtension: "dartbackup",
            filters: [("Dart Backup", "*.dartbackup")]));

        Assert.False(TaskSchedulerCom.TaskExists("__DartGeneratedComProbeNonExistentTask_9F1C__"));
    }

    [Fact]
    public void SpanRuleParsers_HandleLogicalRulesExtrasAndRuleLists()
    {
        Assert.True(CoreConfigBuilder.TrySplitClashRule(
            "  ip-cidr , 192.168.0.0/16 , DIRECT , no-resolve , src ",
            out var type, out var payload, out var target, out var extras));
        Assert.Equal("IP-CIDR", type);
        Assert.Equal("192.168.0.0/16", payload);
        Assert.Equal("DIRECT", target);
        Assert.Equal(["no-resolve", "src"], extras);

        Assert.True(CoreConfigBuilder.TrySplitClashRule(
            "AND,((DOMAIN-SUFFIX,example.com),(DST-PORT,443)),PROXY",
            out var lType, out var lPayload, out var lTarget, out var lExtras));
        Assert.Equal("AND", lType);
        Assert.Equal("((DOMAIN-SUFFIX,example.com),(DST-PORT,443))", lPayload);
        Assert.Equal("PROXY", lTarget);
        Assert.Empty(lExtras);

        var rawList = """
            payload:
              - '+.github.com' # inline comment
              - 'DOMAIN, api.example.com'
              - 'IP-CIDR, 10.0.0.0/8, no-resolve'
              - '2001:db8::/32'
              - '*.cdn.example.net'
            """;
        var clashRules = LocalRulesEngine.RuleListToClashRules(rawList, "direct");
        Assert.Contains("DOMAIN,api.example.com,DIRECT", clashRules);
        Assert.Contains("DOMAIN-SUFFIX,github.com,DIRECT", clashRules);
        Assert.Contains("DOMAIN-WILDCARD,*.cdn.example.net,DIRECT", clashRules);
        Assert.Contains("IP-CIDR,10.0.0.0/8,DIRECT,no-resolve", clashRules);
        Assert.Contains("IP-CIDR6,2001:db8::/32,DIRECT", clashRules);
    }

    private static async Task<string?> ReadHttpRequestLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[4096];
        using var ms = new MemoryStream();
        var headerEnd = -1;
        while (headerEnd < 0)
        {
            var n = await stream.ReadAsync(buf, ct);
            if (n <= 0) return null;
            ms.Write(buf, 0, n);
            var span = ms.GetBuffer().AsSpan(0, (int)ms.Length);
            headerEnd = span.IndexOf("\r\n\r\n"u8);
            if (ms.Length > 1024 * 1024) return null;
        }

        var headerText = Encoding.ASCII.GetString(ms.GetBuffer(), 0, headerEnd);
        var contentLen = 0;
        foreach (var line in headerText.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line.AsSpan(15).Trim(), out var parsed) && parsed > 0)
            {
                contentLen = parsed;
                break;
            }
        }

        var bodyHave = (int)ms.Length - (headerEnd + 4);
        while (bodyHave < contentLen)
        {
            var n = await stream.ReadAsync(buf, ct);
            if (n <= 0) break;
            bodyHave += n;
        }

        return headerText.Split("\r\n")[0];
    }

    private static async Task WriteHttpResponseAsync(
        TcpClient client, NetworkStream stream, int statusCode, string reason, string body, CancellationToken ct)
    {
        var bodyBytes = statusCode == 204 ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body);
        var bodyHeaders = statusCode == 204
            ? ""
            : $"Content-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\n";
        var header = $"HTTP/1.1 {statusCode} {reason}\r\n{bodyHeaders}Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
        if (bodyBytes.Length > 0) await stream.WriteAsync(bodyBytes, ct);
        await stream.FlushAsync(ct);
        try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
        var drain = new byte[512];
        using var drainCts = new CancellationTokenSource(200);
        try { while (await stream.ReadAsync(drain, drainCts.Token) > 0) { } } catch { }
    }

    [Fact]
    public async Task GetEffectiveActiveProfile_SubscriptionReservesNamesBeforeCustomNodes_AndRulesTargetSubNode()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-dup-node-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var ctrl = new DartController(tempDir);
            ctrl.Store.SaveCustomNode(new CustomNodeRecord
            {
                Enabled = true,
                Node = new ProxyNode
                {
                    Name = "HK-01",
                    Type = "socks5",
                    Server = "custom-hk.example.net",
                    Port = 1080,
                    Username = "custom-user",
                    Password = "custom-password"
                }
            });

            // Custom-only mode keeps custom node's exact name when no subscription is active
            var customOnly = ctrl.GetEffectiveActiveProfile();
            Assert.NotNull(customOnly);
            Assert.Equal(DartController.CustomOnlyProfileId, customOnly!.Id);
            Assert.Equal("HK-01", Assert.Single(customOnly.Nodes).Name);

            // Adding an active subscription with "HK-01" lets subscription keep "HK-01" while custom gets suffixed
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-dup",
                Name = "Sub Dup",
                Format = "clash",
                Nodes =
                [
                    new ProxyNode
                    {
                        Name = "HK-01",
                        Type = "trojan",
                        Server = "sub-hk.example.com",
                        Port = 443,
                        Password = "sub-password"
                    },
                    new ProxyNode
                    {
                        Name = "JP-01",
                        Type = "trojan",
                        Server = "sub-jp.example.com",
                        Port = 443,
                        Password = "sub-jp-password"
                    }
                ],
                PolicyGroups =
                [
                    new PolicyGroup { Name = "Streaming", Type = "select", Members = ["HK-01", "JP-01"] }
                ],
                ClashRules =
                [
                    "DOMAIN-SUFFIX,stream.example.com,Streaming",
                    "DOMAIN,direct-hk.example.com,HK-01",
                    "MATCH,Streaming"
                ],
                FallbackNodes = [new FallbackNodeEntry { Name = "HK-01" }]
            }, makeActiveIfNone: true);

            var effective = ctrl.GetEffectiveActiveProfile();
            Assert.NotNull(effective);
            Assert.Equal(3, effective!.Nodes.Count);

            // Custom node stays first for UI display but receives the unique suffix
            Assert.Equal("HK-01 2", effective.Nodes[0].Name);
            Assert.False(string.IsNullOrEmpty(effective.Nodes[0].CustomNodeId));
            Assert.Equal("custom-hk.example.net", effective.Nodes[0].Server);
            Assert.Equal("custom-password", effective.Nodes[0].Password);

            // Subscription node retains its original name and credentials so PolicyGroups/ClashRules stay accurate
            var subHk = Assert.Single(effective.Nodes, n => n.Name == "HK-01");
            Assert.True(string.IsNullOrEmpty(subHk.CustomNodeId));
            Assert.Equal("sub-hk.example.com", subHk.Server);
            Assert.Equal("sub-password", subHk.Password);

            var (_, built) = await ctrl.BuildCurrentConfigInternalAsync();
            var parsed = ClashYamlParser.Parse(built.Yaml);
            var yamlSubHk = Assert.Single(parsed.Nodes, n => n.Name == "HK-01");
            Assert.Equal("sub-hk.example.com", yamlSubHk.Server);
            Assert.Equal("sub-password", yamlSubHk.Password);
            var yamlCustomHk = Assert.Single(parsed.Nodes, n => n.Name == "HK-01 2");
            Assert.Equal("custom-hk.example.net", yamlCustomHk.Server);
            Assert.Equal("custom-password", yamlCustomHk.Password);
            Assert.Contains("HK-01", built.ExpandedGroups.Single(g => g.Name == "Streaming").Members);
            Assert.Contains("DOMAIN,direct-hk.example.com,HK-01", built.Rules);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SetClashModeAsync_CancelledMidFlight_LeavesStoreConsistentWithKernel()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-mode-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var globalSelectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloadConfigEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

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
                            var firstLine = await ReadHttpRequestLineAsync(stream, serverCts.Token);
                            if (firstLine == null) return;
                            if (firstLine.StartsWith("PUT /proxies/GLOBAL ", StringComparison.Ordinal)
                                || firstLine.StartsWith("PATCH /configs ", StringComparison.Ordinal))
                            {
                                globalSelectEntered.TrySetResult();
                                await releaseDelayed.Task.WaitAsync(serverCts.Token);
                            }
                            else if (firstLine.StartsWith("PUT /configs?force=true ", StringComparison.Ordinal))
                            {
                                reloadConfigEntered.TrySetResult();
                                await releaseDelayed.Task.WaitAsync(serverCts.Token);
                            }

                            await WriteHttpResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        try
        {
            using var ctrl = new DartController(tempDir);
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-mode",
                Name = "Mode Test",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "HK-01", Type = "trojan", Server = "hk.example.com", Port = 443, Password = "pw" }]
            }, makeActiveIfNone: true);
            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);
            Assert.Equal("rule", ctrl.Store.CurrentClashMode);

            // 1. Fast path on RoutingSelectionLane superseded by SelectNodeAsync must not leave Store dirty at "global"
            var modeTask = ctrl.SetClashModeAsync("global");
            await globalSelectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await ctrl.SelectNodeAsync("HK-01");
            await Assert.ThrowsAsync<OperationSupersededException>(() => modeTask);
            Assert.Equal("rule", ctrl.Store.CurrentClashMode);
            Assert.Equal("rule", ctrl.Store.GetSettings().ClashMode);
            Assert.Equal("HK-01", ctrl.Store.SelectedNode);

            // 2. Lifecycle block path cancelled mid-reload must revert Store back to "rule"
            using var blockCts = new CancellationTokenSource();
            var blockTask = ctrl.SetClashModeAsync("block", blockCts.Token);
            await reloadConfigEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            blockCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blockTask);
            Assert.Equal("rule", ctrl.Store.CurrentClashMode);
            Assert.Equal("rule", ctrl.Store.GetSettings().ClashMode);
        }
        finally
        {
            releaseDelayed.TrySetResult();
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task NetworkRecovery_PendingPowerResume_SurvivesSubsequentNetworkChange()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-net-resume-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var closeCount = 0;
        var flushCount = 0;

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
                            var firstLine = await ReadHttpRequestLineAsync(stream, serverCts.Token);
                            if (firstLine == null) return;
                            if (firstLine.StartsWith("DELETE /connections ", StringComparison.Ordinal))
                                Interlocked.Increment(ref closeCount);
                            else if (firstLine.StartsWith("POST /cache/dns/flush ", StringComparison.Ordinal))
                                Interlocked.Increment(ref flushCount);

                            await WriteHttpResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        try
        {
            using var ctrl = new DartController(tempDir);
            var logs = new List<string>();
            ctrl.LogAdded += entry => { lock (logs) logs.Add(entry.Line); };
            ctrl.AttachMockRunningCoreForTest(port);

            // Plain network change with unchanged physical NIC fingerprint is ignored
            await ctrl.ScheduleNetworkRecoveryAsync("network change", isPowerResume: false, delayMs: 10);
            Assert.Equal(0, Volatile.Read(ref closeCount));
            Assert.Equal(0, Volatile.Read(ref flushCount));

            // Power resume followed quickly by a network-change event must still execute full recovery
            ctrl.NotifySystemPowerResume();
            Assert.True(ctrl.HasPendingPowerResumeForTest);
            await ctrl.ScheduleNetworkRecoveryAsync("network change", isPowerResume: false, delayMs: 25);

            Assert.Equal(1, Volatile.Read(ref closeCount));
            Assert.Equal(1, Volatile.Read(ref flushCount));
            Assert.False(ctrl.HasPendingPowerResumeForTest);
            lock (logs)
            {
                Assert.Contains(logs, l => l.Contains("Recovered after system resume", StringComparison.Ordinal));
            }

            // Stopping runtime loops clears any pending power-resume flag
            ctrl.NotifySystemPowerResume();
            Assert.True(ctrl.HasPendingPowerResumeForTest);
            await ctrl.ShutdownAsync();
            Assert.False(ctrl.HasPendingPowerResumeForTest);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ClashApiClient_TestNodeDelayAsync_CoalescingIncludesTimeoutAndNeverClobbersValidCache()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var slowReqCount = 0;
        var clobberLongDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherUrlDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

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
                            var firstLine = await ReadHttpRequestLineAsync(stream, serverCts.Token);
                            if (firstLine == null) return;
                            var rawTarget = firstLine.Split(' ')[1];
                            var reqTimeout = 4000;
                            var tIdx = rawTarget.IndexOf("timeout=", StringComparison.Ordinal);
                            if (tIdx >= 0)
                            {
                                var tail = rawTarget.AsSpan(tIdx + 8);
                                var amp = tail.IndexOf('&');
                                if (amp >= 0) tail = tail[..amp];
                                if (int.TryParse(tail, out var parsed)) reqTimeout = parsed;
                            }

                            if (rawTarget.Contains("/SlowNode/", StringComparison.Ordinal))
                            {
                                Interlocked.Increment(ref slowReqCount);
                                if (reqTimeout < 1100)
                                {
                                    await Task.Delay(reqTimeout, serverCts.Token);
                                    await WriteHttpResponseAsync(
                                        client, stream, 504, "Gateway Timeout", """{"message":"timeout"}""", serverCts.Token);
                                }
                                else
                                {
                                    await Task.Delay(1100, serverCts.Token);
                                    await WriteHttpResponseAsync(
                                        client, stream, 200, "OK", """{"delay":1100}""", serverCts.Token);
                                }
                            }
                            else if (rawTarget.Contains("/ClobberNode/", StringComparison.Ordinal))
                            {
                                if (rawTarget.Contains("other-probe.test", StringComparison.Ordinal))
                                {
                                    await otherUrlDone.Task.WaitAsync(serverCts.Token);
                                    await WriteHttpResponseAsync(
                                        client, stream, 504, "Gateway Timeout", """{"message":"timeout"}""", serverCts.Token);
                                }
                                else if (reqTimeout < 1100)
                                {
                                    await clobberLongDone.Task.WaitAsync(serverCts.Token);
                                    await WriteHttpResponseAsync(
                                        client, stream, 504, "Gateway Timeout", """{"message":"timeout"}""", serverCts.Token);
                                }
                                else
                                {
                                    await WriteHttpResponseAsync(
                                        client, stream, 200, "OK", """{"delay":250}""", serverCts.Token);
                                }
                            }
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        try
        {
            using var api = new ClashApiClient();
            api.Configure(port, "");

            // 1. Concurrent 600ms and 4000ms probes against a 1100ms node must not coalesce into one inflight request
            var shortTask = api.TestNodeDelayAsync("SlowNode", "https://probe.test", timeoutMs: 600, force: true);
            var longTask = api.TestNodeDelayAsync("SlowNode", "https://probe.test", timeoutMs: 4000, force: true);
            var shortDelay = await shortTask;
            var longDelay = await longTask;

            Assert.Null(shortDelay);
            Assert.NotNull(longDelay);
            Assert.True(longDelay > 0);
            Assert.Equal(longDelay, api.GetCachedDelay("SlowNode"));
            Assert.True(api.TryGetSessionDelay("SlowNode", out var slowSession) && slowSession == longDelay);
            Assert.Equal(2, Volatile.Read(ref slowReqCount));

            // 2. A short-timeout probe completing late with null must not overwrite an unexpired valid cache/session delay
            var lateFailTask = api.TestNodeDelayAsync("ClobberNode", "https://probe.test", timeoutMs: 600, force: true);
            var fastOkDelay = await api.TestNodeDelayAsync("ClobberNode", "https://probe.test", timeoutMs: 4000, force: true);
            Assert.Equal(250, fastOkDelay);
            Assert.Equal(250, api.GetCachedDelay("ClobberNode"));

            clobberLongDone.TrySetResult();
            Assert.Null(await lateFailTask);
            Assert.Equal(250, api.GetCachedDelay("ClobberNode"));
            Assert.True(api.TryGetSessionDelay("ClobberNode", out var clobberSession) && clobberSession == 250);

            // 3. A sequential force: true timeout after a prior success must clear stale cache and session delay to null
            Assert.Null(await api.TestNodeDelayAsync("ClobberNode", "https://probe.test", timeoutMs: 600, force: true));
            Assert.Null(api.GetCachedDelay("ClobberNode"));
            Assert.True(api.TryGetSessionDelay("ClobberNode", out var afterSeqFail) && afterSeqFail == null);

            // 4. A timeout on a different testUrl must not be blocked by an unexpired success for an earlier testUrl
            var otherUrlFailTask = api.TestNodeDelayAsync("ClobberNode", "https://other-probe.test", timeoutMs: 600, force: true);
            Assert.Equal(250, await api.TestNodeDelayAsync("ClobberNode", "https://probe.test", timeoutMs: 4000, force: true));
            Assert.Equal(250, api.GetCachedDelay("ClobberNode"));

            otherUrlDone.TrySetResult();
            Assert.Null(await otherUrlFailTask);
            Assert.Null(api.GetCachedDelay("ClobberNode"));
            Assert.True(api.TryGetSessionDelay("ClobberNode", out var afterOtherUrl) && afterOtherUrl == null);
        }
        finally
        {
            clobberLongDone.TrySetResult();
            otherUrlDone.TrySetResult();
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }
}
