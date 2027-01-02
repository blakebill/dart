using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Storage;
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

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var secondTask = coord.RunLatestAsync("routing", async ct =>
        {
            await Task.Delay(20, ct);
            return "second";
        });

        await firstObservedCancel.Task.WaitAsync(TimeSpan.FromSeconds(10));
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

        await laneAEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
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
        using (var guard = await coord.AcquireCancellableGuardAsync("lifecycle"))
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

        await runningEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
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
        Assert.True(ProxyProtocolCatalog.TrySplitClashRule(
            "  ip-cidr , 192.168.0.0/16 , DIRECT , no-resolve , src ",
            out var type, out var payload, out var target, out var extras));
        Assert.Equal("IP-CIDR", type);
        Assert.Equal("192.168.0.0/16", payload);
        Assert.Equal("DIRECT", target);
        Assert.Equal(["no-resolve", "src"], extras);

        Assert.True(ProxyProtocolCatalog.TrySplitClashRule(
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

    private sealed class MockSystemProxyBackend : ISystemProxyBackend
    {
        private ProxyRegistrySnapshot _state;
        public bool FailApply { get; set; }
        public bool FailRestore { get; set; }
        public bool FailDisable { get; set; }
        public bool IgnoreApplyWrite { get; set; }
        public int ApplyCount { get; private set; }
        public int RestoreCount { get; private set; }
        public int DisableCount { get; private set; }

        public MockSystemProxyBackend(ProxyRegistrySnapshot? initial = null) => _state = CloneSnap(initial ?? new());

        public ProxyRegistrySnapshot Current => CloneSnap(_state);

        public void SetExternalState(bool enabled, string? server, string? bypass = null) => _state = new()
        {
            Enable = new() { Exists = true, Value = enabled ? "1" : "0" },
            Server = new() { Exists = server != null, Value = server },
            Override = new() { Exists = bypass != null, Value = bypass }
        };

        public ProxyRegistrySnapshot ReadSnapshot() => CloneSnap(_state);

        public void ApplyProxy(string server, string bypass)
        {
            ApplyCount++;
            if (FailApply) throw new UnauthorizedAccessException("Mock ApplyProxy failure.");
            if (IgnoreApplyWrite) return;
            _state = new()
            {
                Enable = new() { Exists = true, Value = "1" },
                Server = new() { Exists = true, Value = server },
                Override = new() { Exists = true, Value = bypass }
            };
        }

        public void RestoreSnapshot(ProxyRegistrySnapshot snapshot)
        {
            RestoreCount++;
            if (FailRestore) throw new UnauthorizedAccessException("Mock RestoreSnapshot failure.");
            _state = CloneSnap(snapshot);
        }

        public void DisableIfServerMatches(string server)
        {
            DisableCount++;
            if (FailDisable) throw new UnauthorizedAccessException("Mock DisableIfServerMatches failure.");
            if (_state.Server.Exists && string.Equals(_state.Server.Value?.Trim(), server.Trim(), StringComparison.OrdinalIgnoreCase))
                _state.Enable = new() { Exists = true, Value = "0" };
        }

        private static ProxyRegistrySnapshot CloneSnap(ProxyRegistrySnapshot s) => new()
        {
            OwnedServer = s.OwnedServer,
            Enable = new() { Exists = s.Enable.Exists, Value = s.Enable.Value },
            Server = new() { Exists = s.Server.Exists, Value = s.Server.Value },
            Override = new() { Exists = s.Override.Exists, Value = s.Override.Value }
        };
    }

    [Fact]
    public async Task SystemProxyService_EnableVerifyDisable_RestoresOriginalSnapshotAndClearsOwnership()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-sysproxy-basic-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new AppStore(tempDir);
            var backend = new MockSystemProxyBackend(new()
            {
                Enable = new() { Exists = true, Value = "1" },
                Server = new() { Exists = true, Value = "corp.proxy.local:8080" },
                Override = new() { Exists = true, Value = "*.corp.local" }
            });
            using var svc = new SystemProxyService(store, backend);

            Assert.False(svc.HasPendingUnrestoredOwnership);
            Assert.True(await svc.EnableOwnedProxyAsync(7890));
            Assert.True(svc.HasPendingUnrestoredOwnership);
            Assert.Equal("1", backend.Current.Enable.Value);
            Assert.Equal("127.0.0.1:7890", backend.Current.Server.Value);
            Assert.Equal(AppConstants.DefaultProxyBypass, backend.Current.Override.Value);

            var (owned, restore) = store.GetSystemProxyOwnership();
            Assert.Equal("127.0.0.1:7890", owned);
            Assert.NotNull(restore);
            Assert.Equal("corp.proxy.local:8080", restore!.Server.Value);

            await svc.DisableOwnedProxyAsync();
            Assert.False(svc.HasPendingUnrestoredOwnership);
            Assert.Equal("1", backend.Current.Enable.Value);
            Assert.Equal("corp.proxy.local:8080", backend.Current.Server.Value);
            Assert.Equal("*.corp.local", backend.Current.Override.Value);

            // Read-back verification failure during EnableOwnedProxyAsync must throw and roll back cleanly
            backend.IgnoreApplyWrite = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => svc.EnableOwnedProxyAsync(7891));
            Assert.False(svc.HasPendingUnrestoredOwnership);
            Assert.Equal("corp.proxy.local:8080", backend.Current.Server.Value);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SystemProxyService_ThirdPartyProxyChange_NeverOverwrittenOnDisableOrBootHeal()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-sysproxy-3p-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new AppStore(tempDir);
            var backend = new MockSystemProxyBackend(new()
            {
                Enable = new() { Exists = true, Value = "0" },
                Server = new() { Exists = false },
                Override = new() { Exists = false }
            });
            using var svc = new SystemProxyService(store, backend);

            Assert.True(await svc.EnableOwnedProxyAsync(7890));
            // Third-party proxy client takes over ProxyServer
            backend.SetExternalState(enabled: true, server: "127.0.0.1:10809", bypass: "localhost;<local>");
            var restoresBefore = backend.RestoreCount;

            await svc.DisableOwnedProxyAsync();
            Assert.False(svc.HasPendingUnrestoredOwnership);
            Assert.Equal(restoresBefore, backend.RestoreCount);
            Assert.Equal("1", backend.Current.Enable.Value);
            Assert.Equal("127.0.0.1:10809", backend.Current.Server.Value);
            Assert.Equal("localhost;<local>", backend.Current.Override.Value);

            // Re-enable and simulate crash + third-party takeover before next boot heal
            backend.SetExternalState(enabled: false, server: null);
            Assert.True(await svc.EnableOwnedProxyAsync(7890));
            backend.SetExternalState(enabled: true, server: "127.0.0.1:10809", bypass: "*.example");
            restoresBefore = backend.RestoreCount;

            await svc.HealStaleProxyOnBootAsync();
            Assert.False(svc.HasPendingUnrestoredOwnership);
            Assert.Equal(restoresBefore, backend.RestoreCount);
            Assert.Equal("1", backend.Current.Enable.Value);
            Assert.Equal("127.0.0.1:10809", backend.Current.Server.Value);
            Assert.Equal("*.example", backend.Current.Override.Value);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SystemProxyService_UserManuallyDisabledProxy_RestoresServerWithoutReEnabling()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-sysproxy-manualoff-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new AppStore(tempDir);
            var backend = new MockSystemProxyBackend(new()
            {
                Enable = new() { Exists = true, Value = "1" },
                Server = new() { Exists = true, Value = "prev.proxy:3128" },
                Override = new() { Exists = true, Value = "*.internal" }
            });
            using var svc = new SystemProxyService(store, backend);

            Assert.True(await svc.EnableOwnedProxyAsync(7890));
            // User manually turns ProxyEnable = 0 in Windows Settings while ProxyServer still points to Dart
            backend.SetExternalState(enabled: false, server: "127.0.0.1:7890", bypass: AppConstants.DefaultProxyBypass);

            await svc.DisableOwnedProxyAsync();
            Assert.False(svc.HasPendingUnrestoredOwnership);
            Assert.Equal("0", backend.Current.Enable.Value);
            Assert.Equal("prev.proxy:3128", backend.Current.Server.Value);
            Assert.Equal("*.internal", backend.Current.Override.Value);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SystemProxyService_RegistryWriteFault_PreservesOwnershipAcrossDisableAndBootHealUntilRetrySucceeds()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-sysproxy-fault-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new AppStore(tempDir);
            var backend = new MockSystemProxyBackend(new()
            {
                Enable = new() { Exists = true, Value = "0" },
                Server = new() { Exists = true, Value = "orig.proxy:8888" },
                Override = new() { Exists = true, Value = "intranet" }
            });
            using var svc = new SystemProxyService(store, backend);

            Assert.True(await svc.EnableOwnedProxyAsync(7890));
            Assert.True(svc.HasPendingUnrestoredOwnership);

            // Inject UnauthorizedAccessException on registry write
            backend.FailRestore = true;
            backend.FailDisable = true;

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => svc.DisableOwnedProxyAsync());
            Assert.True(svc.HasPendingUnrestoredOwnership);
            var (owned1, restore1) = store.GetSystemProxyOwnership();
            Assert.Equal("127.0.0.1:7890", owned1);
            Assert.Equal("orig.proxy:8888", restore1?.Server.Value);

            Assert.False(await svc.TryDisableOwnedProxyAsync());
            Assert.True(svc.HasPendingUnrestoredOwnership);

            // HealStaleProxyOnBootAsync must also keep ownership when restore throws
            await svc.HealStaleProxyOnBootAsync();
            Assert.True(svc.HasPendingUnrestoredOwnership);
            Assert.False(await svc.TryHealStaleProxyOnBootAsync());
            Assert.True(svc.HasPendingUnrestoredOwnership);
            var (owned2, restore2) = store.GetSystemProxyOwnership();
            Assert.Equal("127.0.0.1:7890", owned2);
            Assert.Equal("orig.proxy:8888", restore2?.Server.Value);

            // Once fault clears, retry restores original snapshot and clears ownership
            backend.FailRestore = false;
            backend.FailDisable = false;
            Assert.True(await svc.TryHealStaleProxyOnBootAsync());
            Assert.False(svc.HasPendingUnrestoredOwnership);
            Assert.Equal("0", backend.Current.Enable.Value);
            Assert.Equal("orig.proxy:8888", backend.Current.Server.Value);
            Assert.Equal("intranet", backend.Current.Override.Value);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SystemProxyService_FailedPortChange_ReconcilesPreviousOwnershipSoLaterDisableRestoresOriginal()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-sysproxy-portchg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new AppStore(tempDir);
            var backend = new MockSystemProxyBackend(new()
            {
                Enable = new() { Exists = true, Value = "1" },
                Server = new() { Exists = true, Value = "corp.orig:8080" },
                Override = new() { Exists = true, Value = "*.corp" }
            });
            using var svc = new SystemProxyService(store, backend);

            // 1. Enable on port 7890 succeeds
            Assert.True(await svc.EnableOwnedProxyAsync(7890));
            Assert.Equal("127.0.0.1:7890", backend.Current.Server.Value);

            // 2. Port change to 7891 fails on both ApplyProxy and fallback RestoreSnapshot while registry still points at 7890
            backend.FailApply = true;
            backend.FailRestore = true;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => svc.EnableOwnedProxyAsync(7891));

            // Store ownership MUST be reconciled back to 127.0.0.1:7890 (with original restore snapshot), NOT left at 7891
            Assert.True(svc.HasPendingUnrestoredOwnership);
            var (ownedAfterFail, restoreAfterFail) = store.GetSystemProxyOwnership();
            Assert.Equal("127.0.0.1:7890", ownedAfterFail);
            Assert.NotNull(restoreAfterFail);
            Assert.Equal("127.0.0.1:7890", restoreAfterFail!.OwnedServer);
            Assert.Equal("corp.orig:8080", restoreAfterFail.Server.Value);
            Assert.Equal("127.0.0.1:7890", backend.Current.Server.Value);

            // 3. Once fault clears, DisableOwnedProxyAsync matches 7890, restores original snapshot, and clears ownership
            backend.FailApply = false;
            backend.FailRestore = false;
            await svc.DisableOwnedProxyAsync();
            Assert.False(svc.HasPendingUnrestoredOwnership);
            Assert.Equal("1", backend.Current.Enable.Value);
            Assert.Equal("corp.orig:8080", backend.Current.Server.Value);
            Assert.Equal("*.corp", backend.Current.Override.Value);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SystemProxyBypass_SettingsPersistenceNormalizationAndMerging()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-sysproxy-bypass-norm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new AppStore(tempDir);
            var defaults = store.GetSettings();
            Assert.True(defaults.UseDefaultSystemProxyBypass);
            Assert.Empty(defaults.SystemProxyBypass);
            Assert.Equal(AppConstants.DefaultProxyBypass, ModelNormalizers.BuildEffectiveSystemProxyBypass(defaults));

            var updated = store.UpdateSettings(s =>
            {
                s.UseDefaultSystemProxyBypass = true;
                s.SystemProxyBypass =
                [
                    "  dcg.microsoft.com  ",
                    "DCG.MICROSOFT.COM",
                    "LOCALHOST",
                    "*.corp.local",
                    "bad space.com",
                    "bad\tentry.com",
                    "bad\u0007ctrl.com",
                    "bad;semi.com",
                    "bad,comma.com",
                    "   ",
                    "192.168.50.*"
                ];
            });

            Assert.Equal(["dcg.microsoft.com", "LOCALHOST", "*.corp.local", "192.168.50.*"], updated.SystemProxyBypass);

            // Verify deep clone isolation
            var cloned = updated.Clone();
            cloned.SystemProxyBypass.Add("ephemeral.local");
            Assert.DoesNotContain("ephemeral.local", updated.SystemProxyBypass);

            // Verify persistence across AppStore reload
            var reloaded = new AppStore(tempDir).GetSettings();
            Assert.True(reloaded.UseDefaultSystemProxyBypass);
            Assert.Equal(["dcg.microsoft.com", "LOCALHOST", "*.corp.local", "192.168.50.*"], reloaded.SystemProxyBypass);

            // Merged default + custom deduplicates overlapping entries case-insensitively (e.g. LOCALHOST)
            var merged = ModelNormalizers.BuildEffectiveSystemProxyBypass(reloaded);
            Assert.Equal($"{AppConstants.DefaultProxyBypass};dcg.microsoft.com;*.corp.local;192.168.50.*", merged);

            // Custom-only mode excludes defaults
            var customOnly = ModelNormalizers.BuildEffectiveSystemProxyBypass(false, ["dcg.microsoft.com", "DCG.MICROSOFT.COM", "<local>"]);
            Assert.Equal("dcg.microsoft.com;<local>", customOnly);

            // Custom-only empty list yields empty string
            Assert.Equal("", ModelNormalizers.BuildEffectiveSystemProxyBypass(false, []));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SystemProxyService_CustomBypassModes_ApplyAndVerifyEmptyOverride()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-sysproxy-bypass-modes-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new AppStore(tempDir);
            var backend = new MockSystemProxyBackend(new()
            {
                Enable = new() { Exists = true, Value = "0" },
                Server = new() { Exists = false },
                Override = new() { Exists = false }
            });
            using var svc = new SystemProxyService(store, backend);

            // 1. Default + custom
            store.UpdateSettings(s =>
            {
                s.UseDefaultSystemProxyBypass = true;
                s.SystemProxyBypass = ["dcg.microsoft.com", "localhost"];
            });
            Assert.True(await svc.EnableOwnedProxyAsync(7890));
            Assert.Equal($"{AppConstants.DefaultProxyBypass};dcg.microsoft.com", backend.Current.Override.Value);

            // 2. Custom-only non-empty
            store.UpdateSettings(s =>
            {
                s.UseDefaultSystemProxyBypass = false;
                s.SystemProxyBypass = ["*.corp.local", "<local>"];
            });
            Assert.True(await svc.EnableOwnedProxyAsync(7890));
            Assert.Equal("*.corp.local;<local>", backend.Current.Override.Value);

            // 3. Custom-only empty (UseDefaultSystemProxyBypass = false, SystemProxyBypass = [])
            store.UpdateSettings(s =>
            {
                s.UseDefaultSystemProxyBypass = false;
                s.SystemProxyBypass = [];
            });
            Assert.True(await svc.EnableOwnedProxyAsync(7890));
            Assert.True(backend.Current.Override.Exists);
            Assert.Equal("", backend.Current.Override.Value);

            await svc.DisableOwnedProxyAsync();
            Assert.False(svc.HasPendingUnrestoredOwnership);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SystemProxyService_LiveBypassUpdate_PreservesOriginalRestoreSnapshot()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-sysproxy-live-bypass-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var backend = new MockSystemProxyBackend(new()
            {
                Enable = new() { Exists = true, Value = "1" },
                Server = new() { Exists = true, Value = "corp.proxy.local:8080" },
                Override = new() { Exists = true, Value = "*.corp.local" }
            });
            using var ctrl = new DartController(tempDir, null, backend);
            var genBefore = ctrl.CurrentCoreGeneration;

            // Enable owned system proxy through RuntimeService
            await ctrl.Runtime.ToggleSysProxyAsync(true, 7890, setIntended: true);
            Assert.True(ctrl.Runtime.SystemProxyOn);
            Assert.Equal(AppConstants.DefaultProxyBypass, backend.Current.Override.Value);

            // Live bypass update must immediately update ProxyOverride without restarting core or clobbering restore snapshot
            var appliedLive = await ctrl.SetSystemProxyBypassAsync(true, ["dcg.microsoft.com"]);
            Assert.True(appliedLive);
            Assert.Equal(genBefore, ctrl.CurrentCoreGeneration);
            Assert.Equal($"{AppConstants.DefaultProxyBypass};dcg.microsoft.com", backend.Current.Override.Value);

            var (owned, restore) = ctrl.Store.GetSystemProxyOwnership();
            Assert.Equal("127.0.0.1:7890", owned);
            Assert.NotNull(restore);
            Assert.Equal("corp.proxy.local:8080", restore!.Server.Value);
            Assert.Equal("*.corp.local", restore.Override.Value);

            // Switching to custom-only empty bypass also applies live and preserves restore snapshot
            Assert.True(await ctrl.SetSystemProxyBypassAsync(false, []));
            Assert.Equal("", backend.Current.Override.Value);
            var (_, restoreAfterEmpty) = ctrl.Store.GetSystemProxyOwnership();
            Assert.Equal("corp.proxy.local:8080", restoreAfterEmpty!.Server.Value);
            Assert.Equal("*.corp.local", restoreAfterEmpty.Override.Value);

            // If live ApplyProxy fails, persisted bypass settings roll back to previous values
            backend.FailApply = true;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                ctrl.SetSystemProxyBypassAsync(true, ["should-rollback.local"]));
            var afterFail = ctrl.Store.GetSettings();
            Assert.False(afterFail.UseDefaultSystemProxyBypass);
            Assert.Empty(afterFail.SystemProxyBypass);
            backend.FailApply = false;

            // Disabling system proxy restores the original pre-Dart corporate proxy snapshot
            await ctrl.Runtime.ToggleSysProxyAsync(false, 7890, setIntended: true);
            Assert.Equal("1", backend.Current.Enable.Value);
            Assert.Equal("corp.proxy.local:8080", backend.Current.Server.Value);
            Assert.Equal("*.corp.local", backend.Current.Override.Value);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SystemProxyService_StartGuard_DetectsProxyOverrideDriftAndReappliesConfiguredBypass()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-sysproxy-guard-drift-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new AppStore(tempDir);
            store.UpdateSettings(s =>
            {
                s.UseDefaultSystemProxyBypass = true;
                s.SystemProxyBypass = ["dcg.microsoft.com"];
            });
            var expectedBypass = $"{AppConstants.DefaultProxyBypass};dcg.microsoft.com";
            var backend = new MockSystemProxyBackend(new()
            {
                Enable = new() { Exists = true, Value = "1" },
                Server = new() { Exists = true, Value = "corp.orig:8080" },
                Override = new() { Exists = true, Value = "*.orig.local" }
            });
            using var svc = new SystemProxyService(store, backend)
            {
                GuardIntervalForTest = TimeSpan.FromMilliseconds(25)
            };

            Assert.True(await svc.EnableOwnedProxyAsync(7890));
            Assert.Equal(expectedBypass, backend.Current.Override.Value);

            svc.StartGuard(() => (true, 7890));
            // Externally tamper with ProxyOverride only while ProxyEnable and ProxyServer remain intact
            backend.SetExternalState(enabled: true, server: "127.0.0.1:7890", bypass: "tampered.only");

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && !string.Equals(backend.Current.Override.Value, expectedBypass, StringComparison.Ordinal))
            {
                await Task.Delay(25);
            }
            svc.StopGuard();

            Assert.Equal(expectedBypass, backend.Current.Override.Value);
            var (_, restore) = store.GetSystemProxyOwnership();
            Assert.NotNull(restore);
            Assert.Equal("corp.orig:8080", restore!.Server.Value);
            Assert.Equal("*.orig.local", restore.Override.Value);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ClashApiClient_InternalTimeoutThrowsTimeoutException_WhileCallerCancelThrowsOperationCanceled()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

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
                            await releaseSlow.Task.WaitAsync(serverCts.Token);
                            await WriteHttpResponseAsync(client, stream, 200, "OK", """{"mode":"rule"}""", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        try
        {
            using var api = new ClashApiClient();
            api.Configure(port, "test-secret");

            // 1. SendJsonAsync internal timeout throws TimeoutException (NOT OperationCanceledException)
            var jsonTimeoutEx = await Assert.ThrowsAsync<TimeoutException>(() => api.GetConfigsAsync(timeoutMs: 150));
            Assert.Contains("timed out", jsonTimeoutEx.Message, StringComparison.OrdinalIgnoreCase);

            // 2. SendStatusAsync internal timeout throws TimeoutException (NOT OperationCanceledException)
            var statusTimeoutEx = await Assert.ThrowsAsync<TimeoutException>(
                () => api.SendStatusAsync(HttpMethod.Patch, "/configs", """{"mode":"rule"}""", ms: 150));
            Assert.Contains("timed out", statusTimeoutEx.Message, StringComparison.OrdinalIgnoreCase);

            // 3. Caller cancellation before internal timeout throws OperationCanceledException (NOT TimeoutException)
            using var callerCts = new CancellationTokenSource(120);
            var cancelEx = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => api.GetConfigsAsync(timeoutMs: 5000, ct: callerCts.Token));
            Assert.IsNotType<TimeoutException>(cancelEx);
        }
        finally
        {
            releaseSlow.TrySetResult();
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task ClashApiClient_SendStatusAsync_SurfacesServerErrorMessageOnNonSuccess()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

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
                            if (firstLine.StartsWith("PATCH /configs ", StringComparison.Ordinal))
                            {
                                await WriteHttpResponseAsync(
                                    client,
                                    stream,
                                    400,
                                    "Bad Request",
                                    """{"message":"invalid mode 'bogus' (expected 'rule', 'global', or 'direct')"}""",
                                    serverCts.Token);
                            }
                            else if (firstLine.StartsWith("DELETE /connections/999 ", StringComparison.Ordinal))
                            {
                                await WriteHttpResponseAsync(
                                    client,
                                    stream,
                                    404,
                                    "Not Found",
                                    """{"message":"connection '999' not found"}""",
                                    serverCts.Token);
                            }
                            else if (firstLine.StartsWith("POST /empty-error ", StringComparison.Ordinal))
                            {
                                await WriteHttpResponseAsync(
                                    client,
                                    stream,
                                    500,
                                    "Internal Server Error",
                                    "",
                                    serverCts.Token);
                            }
                            else
                            {
                                await WriteHttpResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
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
            api.Configure(port, "test-secret");

            var badModeEx = await Assert.ThrowsAsync<HttpRequestException>(() => api.PatchModeAsync("bogus"));
            Assert.Equal(HttpStatusCode.BadRequest, badModeEx.StatusCode);
            Assert.Equal("invalid mode 'bogus' (expected 'rule', 'global', or 'direct')", badModeEx.Message);

            var notFoundEx = await Assert.ThrowsAsync<HttpRequestException>(() => api.CloseConnectionAsync("999"));
            Assert.Equal(HttpStatusCode.NotFound, notFoundEx.StatusCode);
            Assert.Equal("connection '999' not found", notFoundEx.Message);

            var emptyErrEx = await Assert.ThrowsAsync<HttpRequestException>(
                () => api.SendStatusAsync(HttpMethod.Post, "/empty-error"));
            Assert.Equal(HttpStatusCode.InternalServerError, emptyErrEx.StatusCode);
            Assert.Contains("HTTP 500", emptyErrEx.Message, StringComparison.Ordinal);

            var nonThrowing = await api.SendStatusAsync(
                HttpMethod.Patch,
                "/configs",
                """{"mode":"bogus"}""",
                ensureOk: false);
            Assert.False(nonThrowing);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task ClashApiClient_VerifyRuntimeConfigAsync_ValidatesModeProxiesRulesAndHandlesMismatchOrTimeout()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var delayConfigsMs = 0;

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
                            var target = firstLine.Split(' ')[1];
                            if (target == "/configs")
                            {
                                var d = Volatile.Read(ref delayConfigsMs);
                                if (d > 0) await Task.Delay(d, serverCts.Token);
                                await WriteHttpResponseAsync(client, stream, 200, "OK", """{"mode":"rule"}""", serverCts.Token);
                            }
                            else if (target == "/proxies")
                            {
                                var body = """{"proxies":{"HK-01":{"name":"HK-01","type":"Trojan"},"JP-01":{"name":"JP-01","type":"Trojan"}}}""";
                                await WriteHttpResponseAsync(client, stream, 200, "OK", body, serverCts.Token);
                            }
                            else if (target == "/rules")
                            {
                                var body = """{"rules":[{"type":"DOMAIN","payload":"a.test","proxy":"HK-01"},"""
                                    + """{"type":"MATCH","payload":"","proxy":"HK-01"}]}""";
                                await WriteHttpResponseAsync(client, stream, 200, "OK", body, serverCts.Token);
                            }
                            else
                            {
                                await WriteHttpResponseAsync(client, stream, 404, "Not Found", "{}", serverCts.Token);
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

            // Full match succeeds
            Assert.True(await api.VerifyRuntimeConfigAsync("rule", ["HK-01", "JP-01"], expectedRuleCount: 2, timeoutMs: 2000));
            // Mode mismatch fails
            Assert.False(await api.VerifyRuntimeConfigAsync("global", ["HK-01"], expectedRuleCount: 2, timeoutMs: 2000));
            // Missing proxy name fails
            Assert.False(await api.VerifyRuntimeConfigAsync("rule", ["HK-01", "US-99"], expectedRuleCount: 2, timeoutMs: 2000));
            // Rule count mismatch fails
            Assert.False(await api.VerifyRuntimeConfigAsync("rule", ["HK-01"], expectedRuleCount: 5, timeoutMs: 2000));

            // Timeout returns false when caller ct is not cancelled
            Volatile.Write(ref delayConfigsMs, 1500);
            Assert.False(await api.VerifyRuntimeConfigAsync("rule", ["HK-01"], expectedRuleCount: 2, timeoutMs: 120));

            // Caller cancellation still propagates OperationCanceledException
            using var callerCts = new CancellationTokenSource(80);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => api.VerifyRuntimeConfigAsync("rule", timeoutMs: 3000, ct: callerCts.Token));
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    private static byte[] CreateSyntheticPeBytes(byte tagByte, int size = 512 * 1024 + 64)
    {
        var data = new byte[size];
        data[0] = (byte)'M';
        data[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x3C, 4), 0x80);
        "PE\0\0"u8.CopyTo(data.AsSpan(0x80, 4));
        data[0x100] = tagByte;
        return data;
    }

    private static byte[] CreateSyntheticFgdBytes(ulong buildUnixSec)
    {
        var data = new byte[64];
        "FGD"u8.CopyTo(data.AsSpan(0, 3));
        data[3] = 0x02;
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16, 8), 64);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(24, 8), 64);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(32, 8), (ulong)data.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(40, 8), buildUnixSec);
        return data;
    }

    [Fact]
    public void CoreManager_RestorePreviousCoreBinaryAndGeoDataIfBroken_RestoresAndCleansBackups()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-core-restore-{Guid.NewGuid():N}");
        var emptyBundled = Path.Combine(tempDir, "bundled");
        Directory.CreateDirectory(emptyBundled);
        try
        {
            var store = new AppStore(tempDir);
            using var core = new CoreManager(store, emptyBundled);
            var updates = new UpdateService(store, core);
            var curBin = Path.Combine(core.FletchDirectory, AppConstants.FletchBinaryName);

            // 1. Corrupt fletch.exe with valid .prev restores binary + version marker
            var prevPe = CreateSyntheticPeBytes(0x41);
            File.WriteAllText(curBin, "corrupt");
            File.WriteAllText(core.FletchVersionMarkerPath, "9.9.9-bad");
            File.WriteAllBytes(core.FletchPreviousBinaryPath, prevPe);
            File.WriteAllText(core.FletchPreviousVersionMarkerPath, "1.2.3");

            Assert.True(core.RestorePreviousCoreBinaryIfBroken());
            Assert.True(FileUtils.IsValidPeExecutable(curBin, 512 * 1024));
            Assert.Equal(0x41, File.ReadAllBytes(curBin)[0x100]);
            Assert.Equal("1.2.3", File.ReadAllText(core.FletchVersionMarkerPath));
            Assert.False(File.Exists(core.FletchPreviousBinaryPath));
            Assert.False(File.Exists(core.FletchPreviousVersionMarkerPath));

            // 2. Valid fletch.exe with stale .prev deletes stale .prev and returns false
            File.WriteAllBytes(core.FletchPreviousBinaryPath, CreateSyntheticPeBytes(0x42));
            File.WriteAllText(core.FletchPreviousVersionMarkerPath, "1.0.0");
            Assert.False(core.RestorePreviousCoreBinaryIfBroken());
            Assert.False(File.Exists(core.FletchPreviousBinaryPath));
            Assert.False(File.Exists(core.FletchPreviousVersionMarkerPath));
            Assert.Equal(0x41, File.ReadAllBytes(curBin)[0x100]);

            // 3. BackupCurrentGeoDataForRollback + corrupt fletch.fgd restores from .prev
            File.WriteAllBytes(core.FletchGeoDataPath, CreateSyntheticFgdBytes(1_700_000_100));
            Assert.True(updates.BackupCurrentGeoDataForRollback());
            Assert.True(File.Exists(core.FletchPreviousGeoDataPath));

            File.WriteAllText(core.FletchGeoDataPath, "corrupt-fgd");
            Assert.True(core.RestorePreviousGeoDataIfBroken());
            Assert.True(FileUtils.TryReadFletchGeoHeader(core.FletchGeoDataPath, out _, out _, out var restoredTs));
            Assert.Equal(1_700_000_100L, restoredTs);
            Assert.False(File.Exists(core.FletchPreviousGeoDataPath));

            // 4. Missing fletch.fgd with valid fletch.fgd.stage restores from .stage
            File.Delete(core.FletchGeoDataPath);
            var stagePath = Path.Combine(core.CoreDataDirectory, "fletch.fgd.stage");
            File.WriteAllBytes(stagePath, CreateSyntheticFgdBytes(1_700_000_200));
            Assert.True(core.RestorePreviousGeoDataIfBroken());
            Assert.True(FileUtils.TryReadFletchGeoHeader(core.FletchGeoDataPath, out _, out _, out var stageTs));
            Assert.Equal(1_700_000_200L, stageTs);
            Assert.False(File.Exists(stagePath));

            // 5. Valid fletch.fgd with stale .prev cleans up .prev and returns false
            File.WriteAllBytes(core.FletchPreviousGeoDataPath, CreateSyntheticFgdBytes(1_700_000_050));
            Assert.False(core.RestorePreviousGeoDataIfBroken());
            Assert.False(File.Exists(core.FletchPreviousGeoDataPath));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RuntimeTransactionPrimitives_GenerateMonotonicIdsAndIndependentRecoveryCts()
    {
        var id1 = TransactionIdGenerator.Next();
        var id2 = TransactionIdGenerator.Next();
        Assert.True(id2 > id1);

        using var recoveryCts = Rt.CreateRecoveryCts(5000);
        Assert.False(recoveryCts.IsCancellationRequested);

        var conflict = new ProfileVersionConflictException("sub-1", "stale ticket");
        Assert.Equal("sub-1", conflict.ProfileId);

        var primary = new TimeoutException("api timeout");
        var secondary = new IOException("rollback failed");
        var recoveryEx = new OperationRecoveryException("recovery needed",
            OperationResultStatus.FailedWithRecoveryRequired, primary, secondary);
        Assert.Equal(OperationResultStatus.FailedWithRecoveryRequired, recoveryEx.Status);
        Assert.Same(primary, recoveryEx.InnerException);
        Assert.Same(secondary, recoveryEx.RecoveryException);

        Assert.True(Enum.IsDefined(RuntimeConsistencyState.SavedNotApplied));
        var runtimeStatus = new CoreRuntimeStatus
        {
            DesiredConfigVersion = 12,
            AppliedConfigVersion = 10,
            HasUnappliedChanges = true
        };
        Assert.Equal(12, runtimeStatus.DesiredConfigVersion);
        Assert.Equal(10, runtimeStatus.AppliedConfigVersion);
        Assert.True(runtimeStatus.HasUnappliedChanges);
    }

    private static RecoveryObservation MakeStartupObs(
        PendingTransactionRecord rec,
        string? currentActiveSubId = "sub-1",
        bool activeProfilePayloadReadable = true,
        string? currentActiveConfigHash = "hash-v1",
        bool previousProfileExistsAndReadable = true,
        string? previousProfileConfigHash = "hash-prev",
        bool currentEnableTun = false,
        bool systemProxyHealedOk = true,
        bool hasUnrestoredSystemProxyOwnership = false,
        bool coreBinaryValid = true,
        bool previousCoreBinaryAvailable = false,
        bool geoDataValid = true,
        bool previousGeoDataAvailable = false,
        bool lastRunning = false,
        bool hasEffectiveProfile = true)
    {
        var activeRead = string.IsNullOrWhiteSpace(currentActiveSubId)
            ? (activeProfilePayloadReadable ? ResourceReadState.NotApplicable : ResourceReadState.ReadError)
            : (activeProfilePayloadReadable ? ResourceReadState.Readable : ResourceReadState.ReadError);
        var prevRead = previousProfileExistsAndReadable ? ResourceReadState.Readable : ResourceReadState.Missing;
        var hasTargetMatch = !string.IsNullOrWhiteSpace(rec.ResourceId)
            && string.Equals(currentActiveSubId, rec.ResourceId, StringComparison.Ordinal);
        var targetRead = hasTargetMatch ? activeRead
            : !string.IsNullOrWhiteSpace(rec.ResourceId) ? ResourceReadState.Missing : ResourceReadState.NotApplicable;
        return new RecoveryObservation(
            ActiveInFlightTransactionIds: new HashSet<string>(StringComparer.Ordinal),
            CurrentActiveSubId: currentActiveSubId,
            ActiveProfileReadState: activeRead,
            CurrentActiveConfigHash: currentActiveConfigHash,
            TargetProfileReadState: targetRead,
            TargetProfileConfigHash: hasTargetMatch ? currentActiveConfigHash : null,
            PreviousProfileReadState: prevRead,
            PreviousProfileConfigHash: previousProfileConfigHash,
            AllProtectedFilesPresent: true,
            MissingProtectedFile: null,
            CurrentEnableTun: currentEnableTun,
            SystemProxyOn: false,
            SystemProxyHealedOk: systemProxyHealedOk,
            HasUnrestoredSystemProxyOwnership: hasUnrestoredSystemProxyOwnership,
            CoreBinaryValid: coreBinaryValid,
            CoreBinaryVersion: null,
            CoreBinarySha256: null,
            PreviousCoreBinaryAvailable: previousCoreBinaryAvailable,
            GeoDataValid: geoDataValid,
            GeoDataSha256: null,
            PreviousGeoDataAvailable: previousGeoDataAvailable,
            IsCoreRunning: false,
            AppliedProfileId: null,
            AppliedConfigHash: null,
            AppliedEnableTun: null,
            LastRunning: lastRunning,
            HasEffectiveProfile: hasEffectiveProfile);
    }

    [Fact]
    public void StartupRecoveryEvaluator_ReadableProfileWithWrongVersionHash_RequiresManualRecovery()
    {
        // 1. RestoreBackup in CommittedIndex with readable profile but wrong hash -> KeepRecoveryRequired
        const string legacyHashOld = "1111111111111111111111111111111111111111111111111111111111111111";
        const string legacyHashV2 = "2222222222222222222222222222222222222222222222222222222222222222";
        const string legacyHashStale = "3333333333333333333333333333333333333333333333333333333333333333";
        var backupRec = new PendingTransactionRecord
        {
            TransactionId = "tx-backup-hash",
            OperationType = "RestoreBackup",
            PreviousValue = "sub-old",
            PreviousRevision = legacyHashOld,
            TargetValue = "sub-backup",
            TargetRevision = legacyHashV2,
            Phase = "CommittedIndex",
            RequiresActiveProfile = true
        };
        var backupWrongHash = RecoveryEvaluator.Evaluate(
            backupRec,
            MakeStartupObs(backupRec, currentActiveSubId: "sub-backup", activeProfilePayloadReadable: true, currentActiveConfigHash: legacyHashStale),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, backupWrongHash.Kind);
        Assert.False(backupWrongHash.ShouldCompleteJournal);
        Assert.Equal("RecoveryRequired", backupWrongHash.UpdatedJournalPhase);

        // RestoreBackup CommittedIndex with non-64-hex malformed TargetRevision is rejected even if strings match
        var backupMalformed = backupRec.Clone();
        backupMalformed.TargetRevision = "hash-backup-v2";
        var backupMalformedDec = RecoveryEvaluator.Evaluate(
            backupMalformed,
            MakeStartupObs(backupMalformed, currentActiveSubId: "sub-backup", activeProfilePayloadReadable: true, currentActiveConfigHash: "hash-backup-v2"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, backupMalformedDec.Kind);
        Assert.False(backupMalformedDec.ShouldCompleteJournal);

        // RestoreBackup CommittedIndex still pointing to old profile ID must also fail (not silently complete)
        var backupWrongId = RecoveryEvaluator.Evaluate(
            backupRec,
            MakeStartupObs(backupRec, currentActiveSubId: "sub-old", activeProfilePayloadReadable: true, currentActiveConfigHash: legacyHashOld),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, backupWrongId.Kind);
        Assert.False(backupWrongId.ShouldCompleteJournal);

        // RestoreBackup CommittedIndex matching target ID and valid legacy 64-hex hash -> CompleteVerified (with partial-scope note)
        var backupVerified = RecoveryEvaluator.Evaluate(
            backupRec,
            MakeStartupObs(backupRec, currentActiveSubId: "sub-backup", activeProfilePayloadReadable: true, currentActiveConfigHash: legacyHashV2),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.CompleteVerified, backupVerified.Kind);
        Assert.True(backupVerified.ShouldCompleteJournal);
        Assert.True(backupVerified.ShouldCleanTempFiles);
        Assert.Contains("Legacy active-profile hash", backupVerified.DiagnosticMessageEn ?? "", StringComparison.Ordinal);

        // RestoreBackup ApplyingExternal still on intact previous -> CleanTempAndComplete; unreadable -> KeepRecoveryRequired
        var backupApplying = backupRec.Clone();
        backupApplying.Phase = "ApplyingExternal";
        var backupPrevIntact = RecoveryEvaluator.Evaluate(
            backupApplying,
            MakeStartupObs(backupApplying, currentActiveSubId: "sub-old", activeProfilePayloadReadable: true, currentActiveConfigHash: legacyHashOld),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.CleanTempAndComplete, backupPrevIntact.Kind);
        Assert.True(backupPrevIntact.ShouldCompleteJournal);
        var backupUnreadable = RecoveryEvaluator.Evaluate(
            backupApplying,
            MakeStartupObs(backupApplying, currentActiveSubId: "sub-backup", activeProfilePayloadReadable: false, currentActiveConfigHash: legacyHashV2),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, backupUnreadable.Kind);
        Assert.False(backupUnreadable.ShouldCompleteJournal);

        // 2. SaveRawSubscription with readable payload but wrong hash -> KeepRecoveryRequired
        var rawRec = new PendingTransactionRecord
        {
            TransactionId = "tx-raw-hash",
            OperationType = "SaveRawSubscription",
            ResourceId = "sub-1",
            PreviousValue = "hash-v1",
            PreviousRevision = "hash-v1",
            TargetValue = "hash-v2",
            TargetRevision = "hash-v2",
            Phase = "CommittedIndex",
            RequiresActiveProfile = true
        };
        var rawWrongHash = RecoveryEvaluator.Evaluate(
            rawRec,
            MakeStartupObs(rawRec, currentActiveSubId: "sub-1", activeProfilePayloadReadable: true, currentActiveConfigHash: "hash-corrupt-v3"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, rawWrongHash.Kind);
        Assert.False(rawWrongHash.ShouldCompleteJournal);

        // SaveRawSubscription in CommittedIndex still on previous hash must NOT complete
        var rawStalePrevInCommitted = RecoveryEvaluator.Evaluate(
            rawRec,
            MakeStartupObs(rawRec, currentActiveSubId: "sub-1", activeProfilePayloadReadable: true, currentActiveConfigHash: "hash-v1"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, rawStalePrevInCommitted.Kind);
        Assert.False(rawStalePrevInCommitted.ShouldCompleteJournal);

        // SaveRawSubscription in ApplyingExternal still untouched on previous hash -> CleanTempAndComplete
        var rawApplying = rawRec.Clone();
        rawApplying.Phase = "ApplyingExternal";
        var rawUntouchedPrev = RecoveryEvaluator.Evaluate(
            rawApplying,
            MakeStartupObs(rawApplying, currentActiveSubId: "sub-1", activeProfilePayloadReadable: true, currentActiveConfigHash: "hash-v1"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.CleanTempAndComplete, rawUntouchedPrev.Kind);
        Assert.True(rawUntouchedPrev.ShouldCompleteJournal);
        Assert.True(rawUntouchedPrev.ShouldCleanTempFiles);

        // SaveRawSubscription matching target hash -> CompleteVerified
        var rawTargetOk = RecoveryEvaluator.Evaluate(
            rawRec,
            MakeStartupObs(rawRec, currentActiveSubId: "sub-1", activeProfilePayloadReadable: true, currentActiveConfigHash: "hash-v2"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.CompleteVerified, rawTargetOk.Kind);
        Assert.True(rawTargetOk.ShouldCompleteJournal);

        // 3. ActivateProfile with readable target profile but wrong TargetRevision -> KeepRecoveryRequired
        var actRec = new PendingTransactionRecord
        {
            TransactionId = "tx-act-hash",
            OperationType = "ActivateProfile",
            ResourceId = "sub-2",
            PreviousValue = "sub-1",
            PreviousRevision = "hash-1",
            TargetValue = "sub-2",
            TargetRevision = "hash-2",
            Phase = "ApplyingExternal",
            RequiresActiveProfile = true
        };
        var actWrongRev = RecoveryEvaluator.Evaluate(
            actRec,
            MakeStartupObs(actRec, currentActiveSubId: "sub-2", activeProfilePayloadReadable: true, currentActiveConfigHash: "hash-unexpected"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, actWrongRev.Kind);
        Assert.False(actWrongRev.ShouldCompleteJournal);

        // ActivateProfile in ApplyingExternal untouched on previous -> CleanTempAndComplete
        var actPrevIntact = RecoveryEvaluator.Evaluate(
            actRec,
            MakeStartupObs(actRec, currentActiveSubId: "sub-1", activeProfilePayloadReadable: true, currentActiveConfigHash: "hash-1"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.CleanTempAndComplete, actPrevIntact.Kind);
        Assert.True(actPrevIntact.ShouldCompleteJournal);

        // ActivateProfile in CommittedIndex still on previous -> KeepRecoveryRequired
        var actCommitted = actRec.Clone();
        actCommitted.Phase = "CommittedIndex";
        var actCommittedPrev = RecoveryEvaluator.Evaluate(
            actCommitted,
            MakeStartupObs(actCommitted, currentActiveSubId: "sub-1", activeProfilePayloadReadable: true, currentActiveConfigHash: "hash-1"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, actCommittedPrev.Kind);
        Assert.False(actCommittedPrev.ShouldCompleteJournal);

        // ActivateProfile matching target ID and hash -> CompleteVerified
        var actVerified = RecoveryEvaluator.Evaluate(
            actCommitted,
            MakeStartupObs(actCommitted, currentActiveSubId: "sub-2", activeProfilePayloadReadable: true, currentActiveConfigHash: "hash-2"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.CompleteVerified, actVerified.Kind);
        Assert.True(actVerified.ShouldCompleteJournal);
    }

    [Fact]
    public void StartupRecoveryEvaluator_NoActiveProfileWhenRequiredOrTargeted_RequiresManualRecovery()
    {
        // ActivateProfile with TargetValue non-empty and RequiresActiveProfile = false still fails when no active profile exists
        var actTargeted = new PendingTransactionRecord
        {
            TransactionId = "tx-no-active-act",
            OperationType = "ActivateProfile",
            PreviousValue = "sub-1",
            TargetValue = "sub-2",
            Phase = "ApplyingExternal",
            RequiresActiveProfile = false
        };
        var actDec = RecoveryEvaluator.Evaluate(
            actTargeted,
            MakeStartupObs(actTargeted, currentActiveSubId: null, activeProfilePayloadReadable: true, currentActiveConfigHash: null),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, actDec.Kind);
        Assert.False(actDec.ShouldCompleteJournal);

        // RestoreBackup with RequiresActiveProfile = true and no active profile -> KeepRecoveryRequired
        var backupReq = new PendingTransactionRecord
        {
            TransactionId = "tx-no-active-backup",
            OperationType = "RestoreBackup",
            PreviousValue = "sub-1",
            TargetValue = "sub-2",
            Phase = "CommittedIndex",
            RequiresActiveProfile = true
        };
        var backupDec = RecoveryEvaluator.Evaluate(
            backupReq,
            MakeStartupObs(backupReq, currentActiveSubId: null, activeProfilePayloadReadable: true, currentActiveConfigHash: null),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, backupDec.Kind);
        Assert.False(backupDec.ShouldCompleteJournal);

        // SaveRawSubscription with ResourceId and no active profile -> KeepRecoveryRequired
        var rawReq = new PendingTransactionRecord
        {
            TransactionId = "tx-no-active-raw",
            OperationType = "SaveRawSubscription",
            ResourceId = "sub-1",
            PreviousRevision = "hash-1",
            TargetRevision = "hash-2",
            Phase = "ApplyingExternal",
            RequiresActiveProfile = true
        };
        var rawDec = RecoveryEvaluator.Evaluate(
            rawReq,
            MakeStartupObs(rawReq, currentActiveSubId: null, activeProfilePayloadReadable: true, currentActiveConfigHash: null),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, rawDec.Kind);
        Assert.False(rawDec.ShouldCompleteJournal);

        // Preparing with RequiresActiveProfile = true and no active profile -> KeepRecoveryRequired
        var prepReq = new PendingTransactionRecord
        {
            TransactionId = "tx-no-active-prep",
            OperationType = "RestoreBackup",
            Phase = "Preparing",
            RequiresActiveProfile = true
        };
        var prepDec = RecoveryEvaluator.Evaluate(
            prepReq,
            MakeStartupObs(prepReq, currentActiveSubId: null, activeProfilePayloadReadable: true, currentActiveConfigHash: null),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, prepDec.Kind);
        Assert.False(prepDec.ShouldCompleteJournal);
    }

    [Fact]
    public void StartupRecoveryEvaluator_RollingBack_ContinuesIncompleteVerifiesCompletedAndRejectsUnavailable()
    {
        var actRollback = new PendingTransactionRecord
        {
            TransactionId = "tx-rb-act",
            OperationType = "ActivateProfile",
            ResourceId = "sub-target",
            PreviousValue = "sub-prev",
            PreviousRevision = "hash-prev",
            TargetValue = "sub-target",
            TargetRevision = "hash-target",
            Phase = "RollingBack",
            RequiresActiveProfile = true
        };

        // Incomplete rollback (still on TargetValue) with readable matching previous -> ContinueRollbackToPrevious
        var contDec = RecoveryEvaluator.Evaluate(
            actRollback,
            MakeStartupObs(
                actRollback,
                currentActiveSubId: "sub-target",
                currentActiveConfigHash: "hash-target",
                previousProfileExistsAndReadable: true,
                previousProfileConfigHash: "hash-prev"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.ContinueRollbackToPrevious, contDec.Kind);
        Assert.False(contDec.ShouldCompleteJournal);
        Assert.Equal("sub-prev", contDec.RollbackTargetProfileId);
        Assert.Equal("RollingBack", contDec.UpdatedJournalPhase);

        // Incomplete rollback when previous profile is unavailable -> KeepRecoveryRequired
        var missingPrevDec = RecoveryEvaluator.Evaluate(
            actRollback,
            MakeStartupObs(
                actRollback,
                currentActiveSubId: "sub-target",
                currentActiveConfigHash: "hash-target",
                previousProfileExistsAndReadable: false,
                previousProfileConfigHash: null),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, missingPrevDec.Kind);
        Assert.False(missingPrevDec.ShouldCompleteJournal);

        // Incomplete rollback when previous profile hash mismatches PreviousRevision -> KeepRecoveryRequired
        var wrongPrevHashDec = RecoveryEvaluator.Evaluate(
            actRollback,
            MakeStartupObs(
                actRollback,
                currentActiveSubId: "sub-target",
                currentActiveConfigHash: "hash-target",
                previousProfileExistsAndReadable: true,
                previousProfileConfigHash: "hash-other"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, wrongPrevHashDec.Kind);
        Assert.False(wrongPrevHashDec.ShouldCompleteJournal);

        // Verified rollback (already back on PreviousValue + PreviousRevision) -> CompleteVerified
        var verifiedDec = RecoveryEvaluator.Evaluate(
            actRollback,
            MakeStartupObs(actRollback, currentActiveSubId: "sub-prev", currentActiveConfigHash: "hash-prev"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.CompleteVerified, verifiedDec.Kind);
        Assert.True(verifiedDec.ShouldCompleteJournal);
        Assert.True(verifiedDec.ShouldCleanTempFiles);

        // SaveRawSubscription RollingBack: incomplete with history -> ContinueRollbackToPrevious; verified -> CompleteVerified
        var rawRollback = new PendingTransactionRecord
        {
            TransactionId = "tx-rb-raw",
            OperationType = "SaveRawSubscription",
            ResourceId = "sub-1",
            PreviousValue = "hash-prev",
            PreviousRevision = "hash-prev",
            TargetValue = "hash-target",
            Phase = "RollingBack"
        };
        var rawCont = RecoveryEvaluator.Evaluate(
            rawRollback,
            MakeStartupObs(
                rawRollback,
                currentActiveSubId: "sub-1",
                currentActiveConfigHash: "hash-target",
                previousProfileExistsAndReadable: true,
                previousProfileConfigHash: "hash-prev"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.ContinueRollbackToPrevious, rawCont.Kind);
        Assert.False(rawCont.ShouldCompleteJournal);
        Assert.Equal("sub-1", rawCont.RollbackTargetProfileId);

        var rawDone = RecoveryEvaluator.Evaluate(
            rawRollback,
            MakeStartupObs(rawRollback, currentActiveSubId: "sub-1", currentActiveConfigHash: "hash-prev"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.CompleteVerified, rawDone.Kind);
        Assert.True(rawDone.ShouldCompleteJournal);

        var rawNoHistory = RecoveryEvaluator.Evaluate(
            rawRollback,
            MakeStartupObs(
                rawRollback,
                currentActiveSubId: "sub-1",
                currentActiveConfigHash: "hash-target",
                previousProfileExistsAndReadable: false,
                previousProfileConfigHash: null),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, rawNoHistory.Kind);
        Assert.False(rawNoHistory.ShouldCompleteJournal);

        // RestoreBackup RollingBack: incomplete -> KeepRecoveryRequired; back on previous -> CompleteVerified
        var backupRollback = new PendingTransactionRecord
        {
            TransactionId = "tx-rb-backup",
            OperationType = "RestoreBackup",
            PreviousValue = "sub-prev",
            PreviousRevision = "hash-prev",
            TargetValue = "sub-backup",
            Phase = "RollingBack"
        };
        var backupIncomplete = RecoveryEvaluator.Evaluate(
            backupRollback,
            MakeStartupObs(backupRollback, currentActiveSubId: "sub-backup", currentActiveConfigHash: "hash-backup"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, backupIncomplete.Kind);
        Assert.False(backupIncomplete.ShouldCompleteJournal);

        var backupDone = RecoveryEvaluator.Evaluate(
            backupRollback,
            MakeStartupObs(backupRollback, currentActiveSubId: "sub-prev", currentActiveConfigHash: "hash-prev"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.CompleteVerified, backupDone.Kind);
        Assert.True(backupDone.ShouldCompleteJournal);

        // Unhealed system proxy during RollingBack -> KeepRecoveryRequired
        var proxyFail = RecoveryEvaluator.Evaluate(
            actRollback,
            MakeStartupObs(actRollback, currentActiveSubId: "sub-prev", currentActiveConfigHash: "hash-prev", systemProxyHealedOk: false),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, proxyFail.Kind);
        Assert.False(proxyFail.ShouldCompleteJournal);
    }

    [Theory]
    [InlineData("Preparing")]
    [InlineData("Prepared")]
    [InlineData("started")]
    public void StartupRecoveryEvaluator_PreparingAndPrepared_VerifiesCleanBaselineAndRejectsMutations(string phase)
    {
        var actPrep = new PendingTransactionRecord
        {
            TransactionId = "tx-prep-act",
            OperationType = "ActivateProfile",
            PreviousValue = "sub-1",
            PreviousRevision = "hash-1",
            TargetValue = "sub-2",
            Phase = phase,
            RequiresActiveProfile = true
        };

        // Clean uncommitted baseline -> CleanTempAndComplete
        var clean = RecoveryEvaluator.Evaluate(
            actPrep,
            MakeStartupObs(actPrep, currentActiveSubId: "sub-1", activeProfilePayloadReadable: true, currentActiveConfigHash: "hash-1"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.CleanTempAndComplete, clean.Kind);
        Assert.True(clean.ShouldCleanTempFiles);
        Assert.True(clean.ShouldCompleteJournal);

        // Unexpected mutation to target profile before commit -> KeepRecoveryRequired
        var mutated = RecoveryEvaluator.Evaluate(
            actPrep,
            MakeStartupObs(actPrep, currentActiveSubId: "sub-2", activeProfilePayloadReadable: true, currentActiveConfigHash: "hash-2"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, mutated.Kind);
        Assert.False(mutated.ShouldCompleteJournal);

        // Corrupt/unreadable payload -> KeepRecoveryRequired
        var corrupt = RecoveryEvaluator.Evaluate(
            actPrep,
            MakeStartupObs(actPrep, currentActiveSubId: "sub-1", activeProfilePayloadReadable: false, currentActiveConfigHash: "hash-1"),
            RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, corrupt.Kind);
        Assert.False(corrupt.ShouldCompleteJournal);

        // UpdateCoreBinary / UpdateGeoData / SwitchTunMode baseline checks
        var corePrep = new PendingTransactionRecord { TransactionId = "tx-p-core", OperationType = "UpdateCoreBinary", Phase = phase };
        Assert.Equal(StartupRecoveryDecisionKind.CleanTempAndComplete,
            RecoveryEvaluator.Evaluate(corePrep, MakeStartupObs(corePrep, coreBinaryValid: true), RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(corePrep, MakeStartupObs(corePrep, coreBinaryValid: false), RecoveryEntryPoint.Startup).Kind);

        var geoPrep = new PendingTransactionRecord { TransactionId = "tx-p-geo", OperationType = "UpdateGeoData", Phase = phase };
        Assert.Equal(StartupRecoveryDecisionKind.CleanTempAndComplete,
            RecoveryEvaluator.Evaluate(geoPrep, MakeStartupObs(geoPrep, geoDataValid: true), RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(geoPrep, MakeStartupObs(geoPrep, geoDataValid: false), RecoveryEntryPoint.Startup).Kind);

        var rawPrep = new PendingTransactionRecord
        {
            TransactionId = "tx-p-raw",
            OperationType = "SaveRawSubscription",
            ResourceId = "sub-1",
            PreviousRevision = "hash-1",
            Phase = phase
        };
        Assert.Equal(StartupRecoveryDecisionKind.CleanTempAndComplete,
            RecoveryEvaluator.Evaluate(rawPrep, MakeStartupObs(rawPrep, currentActiveSubId: "sub-1", currentActiveConfigHash: "hash-1"), RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(rawPrep, MakeStartupObs(rawPrep, currentActiveSubId: "sub-1", currentActiveConfigHash: "hash-mutated"), RecoveryEntryPoint.Startup).Kind);

        var backupPrep = new PendingTransactionRecord
        {
            TransactionId = "tx-p-backup",
            OperationType = "RestoreBackup",
            PreviousValue = "sub-1",
            PreviousRevision = "hash-1",
            Phase = phase
        };
        Assert.Equal(StartupRecoveryDecisionKind.CleanTempAndComplete,
            RecoveryEvaluator.Evaluate(backupPrep, MakeStartupObs(backupPrep, currentActiveSubId: "sub-1", currentActiveConfigHash: "hash-1"), RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(backupPrep, MakeStartupObs(backupPrep, currentActiveSubId: "sub-2", currentActiveConfigHash: "hash-2"), RecoveryEntryPoint.Startup).Kind);

        var tunPrep = new PendingTransactionRecord
        {
            TransactionId = "tx-p-tun",
            OperationType = "SwitchTunMode",
            PreviousValue = "false",
            TargetValue = "true",
            Phase = phase
        };
        Assert.Equal(StartupRecoveryDecisionKind.CleanTempAndComplete,
            RecoveryEvaluator.Evaluate(tunPrep, MakeStartupObs(tunPrep, currentEnableTun: false, systemProxyHealedOk: true), RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(tunPrep, MakeStartupObs(tunPrep, currentEnableTun: true, systemProxyHealedOk: true), RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(tunPrep, MakeStartupObs(tunPrep, currentEnableTun: false, hasUnrestoredSystemProxyOwnership: true), RecoveryEntryPoint.Startup).Kind);
    }

    [Fact]
    public void StartupRecoveryEvaluator_SwitchTunModeRollingBack_HandlesMismatchMatchAndInvalidPrevious()
    {
        var tunRollbackFalse = new PendingTransactionRecord
        {
            TransactionId = "tx-tun-rb-1",
            OperationType = "SwitchTunMode",
            PreviousValue = "false",
            TargetValue = "true",
            Phase = "RollingBack"
        };

        // CurrentEnableTun != PreviousValue -> ContinueRollbackToPrevious
        var incomplete = RecoveryEvaluator.Evaluate(
            tunRollbackFalse, MakeStartupObs(tunRollbackFalse, currentEnableTun: true), RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.ContinueRollbackToPrevious, incomplete.Kind);
        Assert.False(incomplete.ShouldCompleteJournal);
        Assert.Null(incomplete.RollbackTargetProfileId);

        // CurrentEnableTun == PreviousValue -> CompleteVerified
        var verified = RecoveryEvaluator.Evaluate(
            tunRollbackFalse, MakeStartupObs(tunRollbackFalse, currentEnableTun: false), RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.CompleteVerified, verified.Kind);
        Assert.True(verified.ShouldCompleteJournal);

        // Legacy "tun"/"proxy" encoding also works cleanly
        var tunLegacy = new PendingTransactionRecord
        {
            TransactionId = "tx-tun-rb-legacy",
            OperationType = "SwitchTunMode",
            PreviousValue = "tun",
            TargetValue = "proxy",
            Phase = "RollingBack"
        };
        Assert.Equal(StartupRecoveryDecisionKind.ContinueRollbackToPrevious,
            RecoveryEvaluator.Evaluate(tunLegacy, MakeStartupObs(tunLegacy, currentEnableTun: false), RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.CompleteVerified,
            RecoveryEvaluator.Evaluate(tunLegacy, MakeStartupObs(tunLegacy, currentEnableTun: true), RecoveryEntryPoint.Startup).Kind);

        // Invalid/missing PreviousValue -> KeepRecoveryRequired
        var tunInvalid = new PendingTransactionRecord
        {
            TransactionId = "tx-tun-rb-bad",
            OperationType = "SwitchTunMode",
            PreviousValue = "not-a-bool",
            Phase = "RollingBack"
        };
        var invalidDec = RecoveryEvaluator.Evaluate(
            tunInvalid, MakeStartupObs(tunInvalid, currentEnableTun: false), RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, invalidDec.Kind);
        Assert.False(invalidDec.ShouldCompleteJournal);

        // ApplyingExternal/CommittedIndex & RollingBack checks for SwitchTunMode, UpdateCoreBinary, UpdateGeoData
        var tunApplying = new PendingTransactionRecord { TransactionId = "tx-tun-ap", OperationType = "SwitchTunMode", Phase = "ApplyingExternal" };
        Assert.Equal(StartupRecoveryDecisionKind.CleanTempAndComplete,
            RecoveryEvaluator.Evaluate(tunApplying, MakeStartupObs(tunApplying, activeProfilePayloadReadable: true, systemProxyHealedOk: true), RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(tunApplying, MakeStartupObs(tunApplying, activeProfilePayloadReadable: false, systemProxyHealedOk: true), RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(tunApplying, MakeStartupObs(tunApplying, activeProfilePayloadReadable: true, systemProxyHealedOk: false), RecoveryEntryPoint.Startup).Kind);

        var coreApply = new PendingTransactionRecord { TransactionId = "tx-core-ap", OperationType = "UpdateCoreBinary", Phase = "ApplyingExternal" };
        Assert.Equal(StartupRecoveryDecisionKind.CleanTempAndComplete,
            RecoveryEvaluator.Evaluate(coreApply, MakeStartupObs(coreApply, coreBinaryValid: true), RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(coreApply, MakeStartupObs(coreApply, coreBinaryValid: false), RecoveryEntryPoint.Startup).Kind);
        var coreRb = new PendingTransactionRecord { TransactionId = "tx-core-rb", OperationType = "UpdateCoreBinary", Phase = "RollingBack" };
        Assert.Equal(StartupRecoveryDecisionKind.CompleteVerified,
            RecoveryEvaluator.Evaluate(coreRb, MakeStartupObs(coreRb, coreBinaryValid: true), RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(coreRb, MakeStartupObs(coreRb, coreBinaryValid: false), RecoveryEntryPoint.Startup).Kind);

        var geoApply = new PendingTransactionRecord { TransactionId = "tx-geo-ap", OperationType = "UpdateGeoData", Phase = "CommittedIndex" };
        Assert.Equal(StartupRecoveryDecisionKind.CleanTempAndComplete,
            RecoveryEvaluator.Evaluate(geoApply, MakeStartupObs(geoApply, geoDataValid: true), RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(geoApply, MakeStartupObs(geoApply, geoDataValid: false), RecoveryEntryPoint.Startup).Kind);
        var geoRb = new PendingTransactionRecord { TransactionId = "tx-geo-rb", OperationType = "UpdateGeoData", Phase = "RollingBack" };
        Assert.Equal(StartupRecoveryDecisionKind.CompleteVerified,
            RecoveryEvaluator.Evaluate(geoRb, MakeStartupObs(geoRb, geoDataValid: true), RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(geoRb, MakeStartupObs(geoRb, geoDataValid: false), RecoveryEntryPoint.Startup).Kind);
    }

    [Fact]
    public void StartupRecoveryEvaluator_RecoveryRequiredUnknownPhaseAndUnknownOperation_AlwaysKeepRecoveryWithFailureReason()
    {
        // 1. RecoveryRequired phase preserves FailureReason in EN/ZH diagnostic messages
        var recReq = new PendingTransactionRecord
        {
            TransactionId = "tx-rec-req",
            OperationType = "ActivateProfile",
            Phase = "RecoveryRequired",
            FailureReason = "Core start failed on [redacted]"
        };
        var decReq = RecoveryEvaluator.Evaluate(recReq, MakeStartupObs(recReq), RecoveryEntryPoint.Startup);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, decReq.Kind);
        Assert.False(decReq.ShouldCompleteJournal);
        Assert.False(decReq.ShouldCleanTempFiles);
        Assert.Equal("RecoveryRequired", decReq.UpdatedJournalPhase);
        Assert.Contains("Core start failed on [redacted]", decReq.DiagnosticMessageEn);
        Assert.Contains("Core start failed on [redacted]", decReq.DiagnosticMessageZh);

        // 2. Unrecognized & empty phases ALWAYS return KeepRecoveryRequired and preserve FailureReason
        foreach (var badPhase in new[] { "", "   ", "MysteryPhase", "Committed" })
        {
            var recBadPhase = new PendingTransactionRecord
            {
                TransactionId = "tx-bad-phase",
                OperationType = "ActivateProfile",
                Phase = badPhase,
                FailureReason = "Prior crash during phase switch"
            };
            var decBad = RecoveryEvaluator.Evaluate(recBadPhase, MakeStartupObs(recBadPhase), RecoveryEntryPoint.Startup);
            Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, decBad.Kind);
            Assert.False(decBad.ShouldCompleteJournal);
            Assert.Equal("RecoveryRequired", decBad.UpdatedJournalPhase);
            Assert.Contains("Prior crash during phase switch", decBad.DiagnosticMessageEn);
            Assert.Contains("Prior crash during phase switch", decBad.DiagnosticMessageZh);
        }

        // 3. Unknown OperationType across every valid phase ALWAYS returns KeepRecoveryRequired and preserves FailureReason
        foreach (var phase in new[] { "Preparing", "Prepared", "ApplyingExternal", "CommittedIndex", "RollingBack" })
        {
            var recUnknownOp = new PendingTransactionRecord
            {
                TransactionId = "tx-unknown-op",
                OperationType = "UnknownFutureOp",
                Phase = phase,
                FailureReason = "Unsupported op detail"
            };
            var decOp = RecoveryEvaluator.Evaluate(recUnknownOp, MakeStartupObs(recUnknownOp), RecoveryEntryPoint.Startup);
            Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, decOp.Kind);
            Assert.False(decOp.ShouldCompleteJournal);
            Assert.Equal("RecoveryRequired", decOp.UpdatedJournalPhase);
            Assert.Contains("Unsupported op detail", decOp.DiagnosticMessageEn);
            Assert.Contains("Unsupported op detail", decOp.DiagnosticMessageZh);
        }
    }

    [Fact]
    public void TransactionJournal_ExtendedFieldsSanitizeReasonAndMarkRecoveryRequired_RoundTripCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-journal-ext-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var journal = new TransactionJournal(tempDir);
            var rec = journal.Begin(
                operationType: "ActivateProfile",
                resourceId: "sub-2",
                previousValue: "sub-1",
                targetValue: "sub-2",
                phase: "Preparing",
                protectedFiles: ["sub-1-data.json"],
                previousRevision: "hash-prev-01",
                targetRevision: "hash-target-02",
                requiresActiveProfile: true,
                failureReason: "Core start failed on http://127.0.0.1:9090\r\nwith token=secret123");

            Assert.Equal("hash-prev-01", rec.PreviousRevision);
            Assert.Equal("hash-target-02", rec.TargetRevision);
            Assert.True(rec.RequiresActiveProfile);
            Assert.NotNull(rec.FailureReason);
            Assert.Contains("Core start failed on [redacted]", rec.FailureReason);
            Assert.DoesNotContain("127.0.0.1:9090", rec.FailureReason);
            Assert.DoesNotContain("secret123", rec.FailureReason);
            Assert.DoesNotContain('\n', rec.FailureReason);
            Assert.DoesNotContain('\r', rec.FailureReason);

            // Clone preserves all new properties
            var cloned = rec.Clone();
            Assert.Equal(rec.PreviousRevision, cloned.PreviousRevision);
            Assert.Equal(rec.TargetRevision, cloned.TargetRevision);
            Assert.Equal(rec.FailureReason, cloned.FailureReason);
            Assert.Equal(rec.RequiresActiveProfile, cloned.RequiresActiveProfile);

            // UpdatePhase updates targetRevision and sanitizes failureReason
            Assert.True(journal.UpdatePhase(
                rec.TransactionId,
                "ApplyingExternal",
                targetRevision: "hash-target-03",
                failureReason: "Reload failed: Authorization: Bearer jwtTopSecret99 and password=hunter2"));

            var afterUpdate = Assert.Single(new TransactionJournal(tempDir).ListPending());
            Assert.Equal("ApplyingExternal", afterUpdate.Phase);
            Assert.Equal("hash-prev-01", afterUpdate.PreviousRevision);
            Assert.Equal("hash-target-03", afterUpdate.TargetRevision);
            Assert.True(afterUpdate.RequiresActiveProfile);
            Assert.NotNull(afterUpdate.FailureReason);
            Assert.Contains("Reload failed:", afterUpdate.FailureReason);
            Assert.Contains("[redacted]", afterUpdate.FailureReason);
            Assert.DoesNotContain("jwtTopSecret99", afterUpdate.FailureReason);
            Assert.DoesNotContain("hunter2", afterUpdate.FailureReason);

            // MarkRecoveryRequired transitions to RecoveryRequired WITHOUT deleting record and sanitizes URLs/credentials
            Assert.True(journal.MarkRecoveryRequired(
                rec.TransactionId,
                "Rollback error contacting https://user:pass@airport.test/sub?secret=leak99\0after crash"));
            var afterMark = Assert.Single(new TransactionJournal(tempDir).ListPending());
            Assert.Equal("RecoveryRequired", afterMark.Phase);
            Assert.NotNull(afterMark.FailureReason);
            Assert.Contains("Rollback error contacting [redacted] after crash", afterMark.FailureReason);
            Assert.DoesNotContain("airport.test", afterMark.FailureReason);
            Assert.DoesNotContain("leak99", afterMark.FailureReason);
            Assert.DoesNotContain('\0', afterMark.FailureReason);

            // MarkRecoveryRequired with null/whitespace keeps existing FailureReason intact
            Assert.True(journal.MarkRecoveryRequired(rec.TransactionId, "   \r\n "));
            var afterBlankMark = Assert.Single(new TransactionJournal(tempDir).ListPending());
            Assert.Equal("RecoveryRequired", afterBlankMark.Phase);
            Assert.Equal(afterMark.FailureReason, afterBlankMark.FailureReason);

            // Long FailureReason is truncated to <= 256 chars
            var longReason = "Failed: " + new string('x', 400);
            Assert.True(journal.MarkRecoveryRequired(rec.TransactionId, longReason));
            var afterLong = Assert.Single(new TransactionJournal(tempDir).ListPending());
            Assert.NotNull(afterLong.FailureReason);
            Assert.True(afterLong.FailureReason!.Length <= 256);

            // Raw journal file contains zero leaked secrets
            var rawJson = File.ReadAllText(journal.JournalPath);
            Assert.DoesNotContain("127.0.0.1:9090", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret123", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("jwtTopSecret99", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("hunter2", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("airport.test", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("leak99", rawJson, StringComparison.OrdinalIgnoreCase);

            // Unknown transactionId returns false
            Assert.False(journal.MarkRecoveryRequired("does-not-exist", "some reason"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static RecoveryObservation MakeUnifiedObs(
        IReadOnlySet<string>? inFlight = null,
        string? currentActiveSubId = "sub-1",
        ResourceReadState activeRead = ResourceReadState.Readable,
        string? currentActiveConfigHash = "hash-v1",
        ResourceReadState targetRead = ResourceReadState.Readable,
        string? targetConfigHash = "hash-v1",
        ResourceReadState prevRead = ResourceReadState.Readable,
        string? prevConfigHash = "hash-prev",
        bool allProtectedPresent = true,
        string? missingProtected = null,
        bool currentEnableTun = false,
        bool systemProxyOn = false,
        bool systemProxyHealedOk = true,
        bool hasUnrestoredProxy = false,
        bool coreBinaryValid = true,
        string? coreBinaryVersion = "1.5.0",
        string? coreBinarySha256 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        bool prevCoreAvail = false,
        bool geoDataValid = true,
        string? geoDataSha256 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
        bool prevGeoAvail = false,
        bool isCoreRunning = true,
        string? appliedProfileId = "sub-1",
        string? appliedConfigHash = "hash-v1",
        bool? appliedEnableTun = false,
        bool lastRunning = true,
        bool hasEffectiveProfile = true,
        string? actualBackupManifestToken = null,
        bool isStoreTrulyEmpty = false,
        bool backupPayloadFilesHealthy = true) => new(
            ActiveInFlightTransactionIds: inFlight ?? new HashSet<string>(StringComparer.Ordinal),
            CurrentActiveSubId: currentActiveSubId,
            ActiveProfileReadState: activeRead,
            CurrentActiveConfigHash: currentActiveConfigHash,
            TargetProfileReadState: targetRead,
            TargetProfileConfigHash: targetConfigHash,
            PreviousProfileReadState: prevRead,
            PreviousProfileConfigHash: prevConfigHash,
            AllProtectedFilesPresent: allProtectedPresent,
            MissingProtectedFile: missingProtected,
            CurrentEnableTun: currentEnableTun,
            SystemProxyOn: systemProxyOn,
            SystemProxyHealedOk: systemProxyHealedOk,
            HasUnrestoredSystemProxyOwnership: hasUnrestoredProxy,
            CoreBinaryValid: coreBinaryValid,
            CoreBinaryVersion: coreBinaryVersion,
            CoreBinarySha256: coreBinarySha256,
            PreviousCoreBinaryAvailable: prevCoreAvail,
            GeoDataValid: geoDataValid,
            GeoDataSha256: geoDataSha256,
            PreviousGeoDataAvailable: prevGeoAvail,
            IsCoreRunning: isCoreRunning,
            AppliedProfileId: appliedProfileId,
            AppliedConfigHash: appliedConfigHash,
            AppliedEnableTun: appliedEnableTun,
            LastRunning: lastRunning,
            HasEffectiveProfile: hasEffectiveProfile,
            ActualBackupManifestToken: actualBackupManifestToken,
            IsStoreTrulyEmpty: isStoreTrulyEmpty,
            BackupPayloadFilesHealthy: backupPayloadFilesHealthy);

    [Fact]
    public void RecoveryEvaluator_AllThreeEntryPoints_ProduceIdenticalCompletionVerdicts_AndNeverMutateOnRuntimeApply()
    {
        const string binSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string geoSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        var cases = new List<(string Name, PendingTransactionRecord Rec, RecoveryObservation Obs, bool ExpectedComplete, bool ExpectInFlight)>
        {
            ("InFlight_NeverCompletes",
                new() { TransactionId = "tx-live", OperationType = "ActivateProfile", TargetValue = "sub-1", TargetRevision = "hash-v1", Phase = "RecoveryRequired" },
                MakeUnifiedObs(inFlight: new HashSet<string>(["tx-live"], StringComparer.Ordinal)),
                false, true),

            ("ActivateProfile_RecoveryRequired_VerifiedDiskAndRuntime",
                new() { TransactionId = "tx-a1", OperationType = "ActivateProfile", TargetValue = "sub-1", TargetRevision = "hash-v1", Phase = "RecoveryRequired", RequiresActiveProfile = true },
                MakeUnifiedObs(),
                true, false),

            ("ActivateProfile_RecoveryRequired_SameIdDifferentVersion",
                new() { TransactionId = "tx-a2", OperationType = "ActivateProfile", TargetValue = "sub-1", TargetRevision = "hash-v2", Phase = "RecoveryRequired", RequiresActiveProfile = true },
                MakeUnifiedObs(currentActiveConfigHash: "hash-v1", appliedConfigHash: "hash-v1"),
                false, false),

            ("ActivateProfile_RecoveryRequired_DifferentIdSameHash",
                new() { TransactionId = "tx-a3", OperationType = "ActivateProfile", TargetValue = "sub-2", TargetRevision = "hash-v1", Phase = "RecoveryRequired", RequiresActiveProfile = true },
                MakeUnifiedObs(currentActiveSubId: "sub-1", currentActiveConfigHash: "hash-v1", appliedProfileId: "sub-1", appliedConfigHash: "hash-v1"),
                false, false),

            ("ActivateProfile_RecoveryRequired_CoreStopped",
                new() { TransactionId = "tx-a4", OperationType = "ActivateProfile", TargetValue = "sub-1", TargetRevision = "hash-v1", Phase = "RecoveryRequired", RequiresActiveProfile = true },
                MakeUnifiedObs(isCoreRunning: false, appliedProfileId: null, appliedConfigHash: null, appliedEnableTun: null),
                false, false),

            ("ActivateProfile_RollingBack_Incomplete",
                new() { TransactionId = "tx-a5", OperationType = "ActivateProfile", PreviousValue = "sub-prev", PreviousRevision = "hash-prev", TargetValue = "sub-1", Phase = "RollingBack" },
                MakeUnifiedObs(currentActiveSubId: "sub-1", prevRead: ResourceReadState.Readable, prevConfigHash: "hash-prev"),
                false, false),

            ("RestoreBackup_RecoveryRequired_MissingProtectedFile",
                new() { TransactionId = "tx-b1", OperationType = "RestoreBackup", TargetValue = "sub-1", TargetRevision = "hash-v1", Phase = "RecoveryRequired", ProtectedFiles = ["missing.json"], RequiresActiveProfile = true },
                MakeUnifiedObs(allProtectedPresent: false, missingProtected: "missing.json"),
                false, false),

            ("RestoreBackup_RecoveryRequired_EmptyStoreVerified",
                new() { TransactionId = "tx-b2", OperationType = "RestoreBackup", TargetValue = null, TargetRevision = "empty-store", Phase = "RecoveryRequired", RequiresActiveProfile = false },
                MakeUnifiedObs(currentActiveSubId: null, activeRead: ResourceReadState.NotApplicable, currentActiveConfigHash: null, isCoreRunning: false, appliedProfileId: null, appliedConfigHash: null, hasEffectiveProfile: false, isStoreTrulyEmpty: true, backupPayloadFilesHealthy: true),
                true, false),

            ("SaveRawSubscription_NonActiveProfile_VerifiedWithoutRuntimeMatch",
                new() { TransactionId = "tx-s1", OperationType = "SaveRawSubscription", ResourceId = "sub-other", TargetRevision = "hash-other", Phase = "RecoveryRequired", RequiresActiveProfile = false },
                MakeUnifiedObs(currentActiveSubId: "sub-1", targetRead: ResourceReadState.Readable, targetConfigHash: "hash-other", appliedProfileId: "sub-1", appliedConfigHash: "hash-v1"),
                true, false),

            ("SaveRawSubscription_ActiveProfile_StoppedCore_StaysPending",
                new() { TransactionId = "tx-s2", OperationType = "SaveRawSubscription", ResourceId = "sub-1", TargetRevision = "hash-v1", Phase = "RecoveryRequired", RequiresActiveProfile = true },
                MakeUnifiedObs(currentActiveSubId: "sub-1", targetRead: ResourceReadState.Readable, targetConfigHash: "hash-v1", isCoreRunning: false, appliedProfileId: null, appliedConfigHash: null),
                false, false),

            ("SaveRawSubscription_ReadError_Distinguished",
                new() { TransactionId = "tx-s3", OperationType = "SaveRawSubscription", ResourceId = "sub-other", TargetRevision = "hash-other", Phase = "RecoveryRequired" },
                MakeUnifiedObs(targetRead: ResourceReadState.ReadError, targetConfigHash: "hash-other"),
                false, false),

            ("SwitchTunMode_RecoveryRequired_VerifiedTrue",
                new() { TransactionId = "tx-t1", OperationType = "SwitchTunMode", PreviousValue = "false", TargetValue = "true", Phase = "RecoveryRequired" },
                MakeUnifiedObs(currentEnableTun: true, systemProxyOn: false, appliedEnableTun: true),
                true, false),

            ("SwitchTunMode_RecoveryRequired_SystemProxyStillOn",
                new() { TransactionId = "tx-t2", OperationType = "SwitchTunMode", PreviousValue = "false", TargetValue = "true", Phase = "RecoveryRequired" },
                MakeUnifiedObs(currentEnableTun: true, systemProxyOn: true, appliedEnableTun: true),
                false, false),

            ("SwitchTunMode_RecoveryRequired_InvalidTargetValue",
                new() { TransactionId = "tx-t3", OperationType = "SwitchTunMode", PreviousValue = "false", TargetValue = "bogus", Phase = "RecoveryRequired" },
                MakeUnifiedObs(currentEnableTun: true, appliedEnableTun: true),
                false, false),

            ("UpdateCoreBinary_RecoveryRequired_MatchesVersion",
                new() { TransactionId = "tx-c1", OperationType = "UpdateCoreBinary", TargetValue = "v1.5.0", Phase = "RecoveryRequired" },
                MakeUnifiedObs(coreBinaryValid: true, coreBinaryVersion: "1.5.0"),
                true, false),

            ("UpdateCoreBinary_RecoveryRequired_MatchesSha256",
                new() { TransactionId = "tx-c2", OperationType = "UpdateCoreBinary", TargetRevision = $"sha256:{binSha}", Phase = "RecoveryRequired" },
                MakeUnifiedObs(coreBinaryValid: true, coreBinarySha256: binSha),
                true, false),

            ("UpdateCoreBinary_RecoveryRequired_UpdatingPlaceholderRejected",
                new() { TransactionId = "tx-c3", OperationType = "UpdateCoreBinary", TargetValue = "updating", Phase = "RecoveryRequired" },
                MakeUnifiedObs(coreBinaryValid: true, coreBinaryVersion: "1.5.0"),
                false, false),

            ("UpdateGeoData_RecoveryRequired_MatchesSha256",
                new() { TransactionId = "tx-g1", OperationType = "UpdateGeoData", TargetRevision = $"sha256:{geoSha}", Phase = "RecoveryRequired" },
                MakeUnifiedObs(geoDataValid: true, geoDataSha256: geoSha),
                true, false),

            ("UpdateGeoData_RecoveryRequired_WrongDigestRejected",
                new() { TransactionId = "tx-g2", OperationType = "UpdateGeoData", TargetRevision = "sha256:expected-new-fgd-digest", Phase = "RecoveryRequired" },
                MakeUnifiedObs(geoDataValid: true, geoDataSha256: geoSha),
                false, false),

            ("FutureOperation_RecoveryRequired_AlwaysKeptAndNotRetryable",
                new() { TransactionId = "tx-f1", OperationType = "FutureOperation", TargetValue = "sub-1", TargetRevision = "hash-v1", Phase = "RecoveryRequired" },
                MakeUnifiedObs(),
                false, false),
        };

        foreach (var (name, rec, obs, expectedComplete, expectInFlight) in cases)
        {
            var dStartup = RecoveryEvaluator.Evaluate(rec, obs, RecoveryEntryPoint.Startup);
            var dRuntime = RecoveryEvaluator.Evaluate(rec, obs, RecoveryEntryPoint.RuntimeApplySuccess);
            var dManual = RecoveryEvaluator.Evaluate(rec, obs, RecoveryEntryPoint.ManualRetry);

            Assert.True(dStartup.ShouldCompleteJournal == expectedComplete, $"{name} (Startup) expected complete={expectedComplete}");
            Assert.True(dRuntime.ShouldCompleteJournal == expectedComplete, $"{name} (RuntimeApplySuccess) expected complete={expectedComplete}");
            Assert.True(dManual.ShouldCompleteJournal == expectedComplete, $"{name} (ManualRetry) expected complete={expectedComplete}");

            Assert.Equal(expectInFlight, dStartup.IsInFlight);
            Assert.Equal(expectInFlight, dRuntime.IsInFlight);
            Assert.Equal(expectInFlight, dManual.IsInFlight);

            // RuntimeApplySuccess is strictly verification-only: never cleans temp files or requests rollback mutation
            Assert.False(dRuntime.ShouldCleanTempFiles);
            Assert.NotEqual(StartupRecoveryDecisionKind.ContinueRollbackToPrevious, dRuntime.Kind);
        }

        // Verify ReadError diagnostic wording vs Missing wording
        var readErrDec = RecoveryEvaluator.Evaluate(
            new() { TransactionId = "tx-re", OperationType = "SaveRawSubscription", ResourceId = "sub-other", TargetRevision = "h1", Phase = "RecoveryRequired" },
            MakeUnifiedObs(targetRead: ResourceReadState.ReadError), RecoveryEntryPoint.Startup);
        Assert.Contains("read error", readErrDec.DiagnosticMessageEn ?? "", StringComparison.OrdinalIgnoreCase);

        var missingDec = RecoveryEvaluator.Evaluate(
            new() { TransactionId = "tx-mi", OperationType = "SaveRawSubscription", ResourceId = "sub-other", TargetRevision = "h1", Phase = "RecoveryRequired" },
            MakeUnifiedObs(targetRead: ResourceReadState.Missing), RecoveryEntryPoint.Startup);
        Assert.Contains("missing", missingDec.DiagnosticMessageEn ?? "", StringComparison.OrdinalIgnoreCase);

        // Verify FutureOperation & invalid SwitchTunMode report CanRetry == false
        var futureDec = RecoveryEvaluator.Evaluate(
            new() { TransactionId = "tx-fu", OperationType = "FutureOperation", Phase = "RecoveryRequired" },
            MakeUnifiedObs(), RecoveryEntryPoint.ManualRetry);
        Assert.False(futureDec.CanRetry);
    }

    [Fact]
    public void TransactionJournal_FailClosedReadWriteCasAndProtectedFiles_NeverDropRecordsOrPruneOnFault()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-journal-failclosed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new AppStore(tempDir);
            var journal = new TransactionJournal(tempDir);

            // 1. Missing journal file -> TryListPending succeeds with empty list
            Assert.True(journal.TryListPending(out var emptyList, out var noErr));
            Assert.Empty(emptyList);
            Assert.Null(noErr);

            // 2. Seed record & verify CAS mismatch does NOT delete
            var rec = journal.Begin("ActivateProfile", "sub-2", "sub-1", "sub-2", "RecoveryRequired",
                protectedFiles: ["keep-me.json"], previousRevision: "h1", targetRevision: "h2");
            Assert.True(journal.TryListPending(out var seeded, out _));
            Assert.Single(seeded);

            Assert.False(journal.TryCompleteVerified(rec.TransactionId, "ApplyingExternal", "sub-2", "h2", out var ch1, out var io1));
            Assert.True(ch1);
            Assert.Null(io1);
            Assert.False(journal.TryCompleteVerified(rec.TransactionId, "RecoveryRequired", "sub-wrong", "h2", out var ch2, out var io2));
            Assert.True(ch2);
            Assert.Null(io2);
            Assert.False(journal.TryCompleteVerified(rec.TransactionId, "RecoveryRequired", "sub-2", "h-wrong", out var ch3, out var io3));
            Assert.True(ch3);
            Assert.Null(io3);
            Assert.Single(journal.ListPending());

            // 3. SimulatedReadFaultForTest -> TryListPending fails closed with sanitized error
            journal.SimulatedReadFaultForTest = () => new IOException("Disk read lock token=secret999");
            Assert.False(journal.TryListPending(out var faultedList, out var readErr));
            Assert.Empty(faultedList);
            Assert.NotNull(readErr);
            Assert.DoesNotContain("secret999", readErr);
            journal.SimulatedReadFaultForTest = null;

            // 4. SimulatedWriteFaultForTest -> TryCompleteVerified fails closed with ioError and leaves record on disk
            journal.SimulatedWriteFaultForTest = () => new IOException("Disk full during write");
            Assert.False(journal.TryCompleteVerified(rec.TransactionId, "RecoveryRequired", "sub-2", "h2", out var chW, out var ioW));
            Assert.False(chW);
            Assert.Contains("Disk full", ioW ?? "");
            Assert.Single(journal.ListPending());
            journal.SimulatedWriteFaultForTest = null;

            // 5. Exact CAS match completes cleanly
            Assert.True(journal.TryCompleteVerified(rec.TransactionId, "RecoveryRequired", "sub-2", "h2",
                out var chOk, out var ioOk));
            Assert.False(chOk);
            Assert.Null(ioOk);
            Assert.Empty(journal.ListPending());

            // 6. Corrupt journal JSON -> TryListPending & TryGetProtectedPayloadFiles fail closed AND PruneOrphanPayloads skips deletion
            var orphanPath = Path.Combine(store.ProfilesDirectory, "must-survive-corrupt-journal.json");
            File.WriteAllText(orphanPath, """{"safe":true}""");
            File.WriteAllText(journal.JournalPath, "{corrupt-json");

            Assert.False(journal.TryListPending(out _, out var corruptErr));
            Assert.False(string.IsNullOrWhiteSpace(corruptErr));
            Assert.False(TransactionJournal.TryGetProtectedPayloadFiles(tempDir, out _));

            store.PruneOrphanPayloads();
            Assert.True(File.Exists(orphanPath), "PruneOrphanPayloads must skip deletion when pending-transactions.json is unreadable.");

            // 7. CompleteSupersededForExplicitOperation supersedes UpdateGeoData/UpdateCoreBinary even when ResourceId is null,
            //    while ActivateProfile still matches TargetValue strictly
            FileUtils.TryDelete(journal.JournalPath);
            var coord = new RecoveryCoordinator(journal);
            var geoNullRes = journal.Begin("UpdateGeoData", resourceId: null, previousValue: null,
                targetValue: "sha256:old-unreached", phase: "RecoveryRequired", targetRevision: "sha256:old-unreached");
            var coreNullRes = journal.Begin("UpdateCoreBinary", resourceId: null, previousValue: "1.0.0",
                targetValue: "1.1.0", phase: "RecoveryRequired", targetRevision: "1.1.0");
            var actNullRes = journal.Begin("ActivateProfile", resourceId: null, previousValue: "sub-1",
                targetValue: "sub-other", phase: "RecoveryRequired", targetRevision: "h-other");

            Assert.Equal(1, coord.CompleteSupersededForExplicitOperation(
                "UpdateGeoData", AppConstants.FletchGeoDataFileName, "tx-geo-new", "Verified GeoData update", null));
            Assert.Equal(1, coord.CompleteSupersededForExplicitOperation(
                "UpdateCoreBinary", AppConstants.FletchBinaryName, "tx-core-new", "Verified Core update", null));
            Assert.Equal(0, coord.CompleteSupersededForExplicitOperation(
                "ActivateProfile", "sub-1", "tx-act-unrelated", "Different profile", null));

            var remainingAfterSupersede = journal.ListPending();
            var keptAct = Assert.Single(remainingAfterSupersede);
            Assert.Equal(actNullRes.TransactionId, keptAct.TransactionId);
            Assert.DoesNotContain(remainingAfterSupersede, r => r.TransactionId == geoNullRes.TransactionId);
            Assert.DoesNotContain(remainingAfterSupersede, r => r.TransactionId == coreNullRes.TransactionId);

            Assert.Equal(1, coord.CompleteSupersededForExplicitOperation(
                "ActivateProfile", "sub-other", "tx-act-match", "Same profile", null));
            Assert.Empty(journal.ListPending());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TransactionJournal_AsyncWorkflowAndValidatedCache_AvoidsRedundantReads_ReloadsOnExternalEdit_AndInvalidatesOnFaults()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-journal-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var journal = new TransactionJournal(tempDir);

            // 1. Sequential 3-phase async workflow starting from empty performs zero disk reads
            var rec = await journal.BeginAsync(
                "ActivateProfile", "sub-2", "sub-1", "sub-2", "ApplyingExternal",
                protectedFiles: ["payload-1.json"], previousRevision: "rev-1", targetRevision: "rev-2");
            Assert.Equal(0, journal.DiskReadCountForTest);

            Assert.True(await journal.UpdatePhaseAsync(rec.TransactionId, "CommittedIndex", targetRevision: "rev-2b"));
            Assert.Equal(0, journal.DiskReadCountForTest);

            Assert.True(await journal.CompleteAsync(rec.TransactionId));
            Assert.Equal(0, journal.DiskReadCountForTest);
            Assert.Empty(journal.ListPending());
            Assert.Equal(0, journal.DiskReadCountForTest);

            // 2. Warm reload from existing file reads disk once, then sequential transitions hit cache
            var rec2 = await journal.BeginAsync("RestoreBackup", "sub-3", "sub-2", "sub-3", "ApplyingExternal",
                previousRevision: "m1", targetRevision: "m2");
            var readerJournal = new TransactionJournal(tempDir);
            Assert.Single(readerJournal.ListPending());
            Assert.Equal(1, readerJournal.DiskReadCountForTest);

            Assert.True(await readerJournal.UpdatePhaseAsync(rec2.TransactionId, "RollingBack"));
            Assert.Equal(1, readerJournal.DiskReadCountForTest);
            Assert.True(await readerJournal.MarkRecoveryRequiredAsync(rec2.TransactionId, "restart failed token=secret123"));
            Assert.Equal(1, readerJournal.DiskReadCountForTest);

            var casOk1 = readerJournal.TryCompleteVerified(
                rec2.TransactionId, "ApplyingExternal", "sub-3", "m2", out var casChanged1, out var casErr1);
            Assert.False(casOk1);
            Assert.True(casChanged1);
            Assert.Null(casErr1);
            Assert.Equal(1, readerJournal.DiskReadCountForTest);

            // 3. External modification by another TransactionJournal instance triggers automatic reload
            var externalJournal = new TransactionJournal(tempDir);
            var externalRec = await externalJournal.BeginAsync("UpdateGeoData", "fletch.fgd", "sha-old", "sha-new", "ApplyingExternal");
            var afterExternal = readerJournal.ListPending();
            Assert.Equal(2, afterExternal.Count);
            Assert.Contains(afterExternal, r => r.TransactionId == externalRec.TransactionId);
            Assert.Equal(2, readerJournal.DiskReadCountForTest);

            // 4. SimulatedReadFaultForTest invalidates cache and fails closed; clearing reloads cleanly from disk
            readerJournal.SimulatedReadFaultForTest = () => new IOException("Read lock token=secret456");
            Assert.False(readerJournal.TryListPending(out var faulted, out var readErr));
            Assert.Empty(faulted);
            Assert.NotNull(readErr);
            Assert.DoesNotContain("secret456", readErr);

            var casFaultOk = readerJournal.TryCompleteVerified(
                rec2.TransactionId, "RecoveryRequired", "sub-3", "m2", out var casFaultChanged, out var casFaultErr);
            Assert.False(casFaultOk);
            Assert.False(casFaultChanged);
            Assert.NotNull(casFaultErr);

            readerJournal.SimulatedReadFaultForTest = null;
            Assert.Equal(2, readerJournal.ListPending().Count);
            Assert.Equal(3, readerJournal.DiskReadCountForTest);

            // 5. SimulatedWriteFaultForTest invalidates cache and preserves record on disk
            readerJournal.SimulatedWriteFaultForTest = () => new IOException("Disk full");
            var writeFaultOk = readerJournal.TryCompleteVerified(
                rec2.TransactionId, "RecoveryRequired", "sub-3", "m2", out var writeFaultChanged, out var writeFaultErr);
            Assert.False(writeFaultOk);
            Assert.False(writeFaultChanged);
            Assert.Contains("Disk full", writeFaultErr ?? "");
            readerJournal.SimulatedWriteFaultForTest = null;

            Assert.Equal(2, readerJournal.ListPending().Count);
            Assert.Equal(4, readerJournal.DiskReadCountForTest);

            // 6. Exact CAS match via TryCompleteVerified completes cleanly from cache
            var casOk2 = readerJournal.TryCompleteVerified(
                rec2.TransactionId, "RecoveryRequired", "sub-3", "m2", out var casChanged2, out var casErr2);
            Assert.True(casOk2);
            Assert.False(casChanged2);
            Assert.Null(casErr2);
            Assert.Equal(4, readerJournal.DiskReadCountForTest);

            Assert.True(await readerJournal.CompleteAsync(externalRec.TransactionId));
            Assert.Empty(readerJournal.ListPending());
            Assert.Equal(4, readerJournal.DiskReadCountForTest);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static HydratedSubscription CreateSimpleRuntimeSub(string id = "sub-rt", string nodeName = "HK-01") => new()
    {
        Id = id,
        Name = "Runtime Test",
        Format = "clash",
        Nodes =
        [
            new ProxyNode
            {
                Name = nodeName,
                Type = "trojan",
                Server = "hk.example.com",
                Port = 443,
                Password = "pw"
            }
        ]
    };

    [Fact]
    public async Task RuntimeService_SingleEntryLifecycleSerialization_SupersedesStaleAndBlocksReentrancy()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-rt-serial-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var proxyBackend = new MockSystemProxyBackend();
            using var ctrl = new DartController(tempDir, bundledBinDirectory: tempDir, proxyBackend: proxyBackend);
            var sub = CreateSimpleRuntimeSub();
            ctrl.Store.SaveSubscription(sub, makeActiveIfNone: true);
            ctrl.AttachMockRunningCoreForTest(apiPort: 29101, initTopology: true);

            // 1. Nested re-entry into CoreLifecycleLane throws immediately (no deadlock) and preserves lane health
            Assert.False(ctrl.Runtime.IsInLifecycleLane);
            await ctrl.Runtime.RunLifecycleAsync(async _ =>
            {
                Assert.True(ctrl.Runtime.IsInLifecycleLane);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ctrl.Runtime.RunLifecycleAsync(_ => Task.CompletedTask));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ctrl.Runtime.RunExclusiveStopAsync(false));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ctrl.Runtime.AcquireExclusiveLifecycleGuardAsync());
            });
            Assert.Equal(3, ctrl.Runtime.ReentrancyViolationCount);
            Assert.False(ctrl.Runtime.IsInLifecycleLane);
            Assert.False(ctrl.Runtime.IsLifecycleBusy);

            // 2. Concurrent RestartCoreIfRunningAsync: older superseded cleanly, newer executes once with zero nesting
            var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var activeReloads = 0;
            var maxConcurrentReloads = 0;
            var completedReloads = 0;
            var callIndex = 0;
            var entryBefore = ctrl.Runtime.LifecycleEntryCount;
            var violationsBefore = ctrl.Runtime.ReentrancyViolationCount;

            ctrl.HotReloadTestHook = async (_, _, _, ct) =>
            {
                Assert.True(ctrl.Runtime.IsInLifecycleLane);
                var idx = Interlocked.Increment(ref callIndex);
                var cur = Interlocked.Increment(ref activeReloads);
                int prev;
                do { prev = Volatile.Read(ref maxConcurrentReloads); }
                while (cur > prev && Interlocked.CompareExchange(ref maxConcurrentReloads, cur, prev) != prev);
                try
                {
                    if (idx == 1)
                    {
                        firstEntered.TrySetResult();
                        try { await Task.Delay(TimeSpan.FromSeconds(10), ct); }
                        catch (OperationCanceledException)
                        {
                            firstCancelled.TrySetResult();
                            throw;
                        }
                    }
                    Interlocked.Increment(ref completedReloads);
                    return true;
                }
                finally { Interlocked.Decrement(ref activeReloads); }
            };

            var t1 = ctrl.RestartCoreIfRunningAsync();
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(ctrl.Runtime.IsLifecycleBusy);

            var t2 = ctrl.RestartCoreIfRunningAsync();
            await firstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<OperationSupersededException>(() => t1);
            await t2;

            Assert.Equal(1, maxConcurrentReloads);
            Assert.Equal(1, completedReloads);
            Assert.Equal(2, ctrl.Runtime.HotReloadCallCount);
            Assert.Equal(0, ctrl.Runtime.StartCallCount);
            Assert.Equal(entryBefore + 2, ctrl.Runtime.LifecycleEntryCount);
            Assert.Equal(violationsBefore, ctrl.Runtime.ReentrancyViolationCount);
            Assert.False(ctrl.Runtime.IsLifecycleBusy);

            // 3. Direct RuntimeService.RunLifecycleAsync + StartCandidateUnlockedAsync with 3 overlapping starts: middle queued request never runs
            ctrl.HotReloadTestHook = null;
            ctrl.Runtime.ForceCoreRunningForTest = false;
            ctrl.Runtime.RunningTopology = null;
            var start1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var start1Canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var startedTag = new List<string>();
            var entryBeforeApply = ctrl.Runtime.LifecycleEntryCount;
            var startBeforeApply = ctrl.Runtime.StartCallCount;

            ctrl.Runtime.StartCoreTestHook = async (prep, ct) =>
            {
                Assert.True(ctrl.Runtime.IsInLifecycleLane);
                var tag = prep.Profile.Name;
                lock (startedTag) startedTag.Add(tag);
                if (tag == "Req-1")
                {
                    start1Entered.TrySetResult();
                    try { await Task.Delay(TimeSpan.FromSeconds(10), ct); }
                    catch (OperationCanceledException)
                    {
                        start1Canceled.TrySetResult();
                        throw;
                    }
                }
                ctrl.Runtime.ForceCoreRunningForTest = true;
            };

            async Task<PreparedKernelApply> MakePreparedAsync(string name, CancellationToken ct)
            {
                var p = CreateSimpleRuntimeSub(sub.Id);
                p.Name = name;
                var (_, built, snap) = await ctrl.BuildPreparedCandidateConfigAsync(p, ct: ct);
                return new(p, snap.SettingsSnapshot, built, snap);
            }

            Task<ConfigApplyTicket?> RunStartCandidateAsync(string name) => ctrl.Runtime.RunLifecycleAsync(async opCt =>
            {
                await ctrl.Runtime.CancelProbeLaneAsync();
                var prepared = await MakePreparedAsync(name, opCt);
                return await ctrl.Runtime.StartCandidateUnlockedAsync(prepared, opCt);
            });

            var a1 = RunStartCandidateAsync("Req-1");
            await start1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var a2 = RunStartCandidateAsync("Req-2");
            var a3 = RunStartCandidateAsync("Req-3");

            await start1Canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<OperationSupersededException>(() => a1);
            await Assert.ThrowsAsync<OperationSupersededException>(() => a2);
            var ticket3 = await a3;

            Assert.NotNull(ticket3);
            Assert.Equal("Req-3", ticket3!.EffectiveProfile?.Name);
            lock (startedTag) Assert.Equal(["Req-1", "Req-3"], startedTag);
            Assert.Equal(startBeforeApply + 2, ctrl.Runtime.StartCallCount);
            Assert.Equal(entryBeforeApply + 2, ctrl.Runtime.LifecycleEntryCount);
            Assert.Equal(violationsBefore, ctrl.Runtime.ReentrancyViolationCount);
            Assert.Equal(CoreRuntimeState.Running, ctrl.RuntimeState);
            Assert.False(ctrl.Runtime.IsLifecycleBusy);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task RuntimeService_HotReloadFallbackToRestart_RunsUnlockedInSameGuardAndAdvancesGeneration()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-rt-fallback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var proxyBackend = new MockSystemProxyBackend();
            using var ctrl = new DartController(tempDir, bundledBinDirectory: tempDir, proxyBackend: proxyBackend);
            ctrl.Store.UpdateSettings(s => s.AutoSetSystemProxy = false);
            ctrl.Store.SaveSubscription(CreateSimpleRuntimeSub(), makeActiveIfNone: true);
            ctrl.AttachMockRunningCoreForTest(apiPort: 29102, initTopology: true);

            var genBefore = ctrl.CurrentCoreGeneration;
            Assert.True(ctrl.Runtime.IsSameRunningGeneration(genBefore));

            var steps = new List<string>();
            long entryAtReload = -1, entryAtStop = -1, entryAtStart = -1;
            var entry0 = ctrl.Runtime.LifecycleEntryCount;
            var reload0 = ctrl.Runtime.HotReloadCallCount;
            var stop0 = ctrl.Runtime.StopCallCount;
            var start0 = ctrl.Runtime.StartCallCount;

            ctrl.HotReloadTestHook = (_, _, _, _) =>
            {
                Assert.True(ctrl.Runtime.IsInLifecycleLane);
                entryAtReload = ctrl.Runtime.LifecycleEntryCount;
                steps.Add("hot-reload");
                return Task.FromResult(false);
            };
            ctrl.Runtime.StopCoreTestHook = () =>
            {
                Assert.True(ctrl.Runtime.IsInLifecycleLane);
                Assert.Equal(CoreRuntimeState.Restarting, ctrl.RuntimeState);
                entryAtStop = ctrl.Runtime.LifecycleEntryCount;
                steps.Add("stop");
                ctrl.Runtime.ForceCoreRunningForTest = false;
                return Task.CompletedTask;
            };
            ctrl.Runtime.StartCoreTestHook = (_, _) =>
            {
                Assert.True(ctrl.Runtime.IsInLifecycleLane);
                Assert.Equal(CoreRuntimeState.Restarting, ctrl.RuntimeState);
                entryAtStart = ctrl.Runtime.LifecycleEntryCount;
                steps.Add("start");
                ctrl.Runtime.ForceCoreRunningForTest = true;
                return Task.CompletedTask;
            };

            await ctrl.RestartCoreIfRunningAsync();

            var genAfter = ctrl.CurrentCoreGeneration;
            Assert.Equal(["hot-reload", "stop", "start"], steps);
            Assert.Equal(entry0 + 1, ctrl.Runtime.LifecycleEntryCount);
            Assert.Equal(entry0 + 1, entryAtReload);
            Assert.Equal(entry0 + 1, entryAtStop);
            Assert.Equal(entry0 + 1, entryAtStart);
            Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);
            Assert.Equal(reload0 + 1, ctrl.Runtime.HotReloadCallCount);
            Assert.Equal(stop0 + 1, ctrl.Runtime.StopCallCount);
            Assert.Equal(start0 + 1, ctrl.Runtime.StartCallCount);
            Assert.True(genAfter >= genBefore + 2, $"Expected generation to advance across stop+start: {genBefore} -> {genAfter}");
            Assert.False(ctrl.Runtime.IsSameRunningGeneration(genBefore));
            Assert.True(ctrl.Runtime.IsSameRunningGeneration(genAfter));
            Assert.Equal(CoreRuntimeState.Running, ctrl.RuntimeState);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.False(ctrl.Runtime.IsLifecycleBusy);

            // Stale ticket targeting pre-restart generation must be rejected
            var (curSnap, _) = ctrl.ApplyTracker.SyncDesired(ctrl.CaptureCurrentDesiredSnapshot());
            var staleTicket = ctrl.ApplyTracker.CreateTicket(curSnap, ctrl.GetEffectiveActiveProfile(), genBefore);
            Assert.False(ctrl.ApplyTracker.TryConfirmApplied(
                staleTicket, ctrl.CurrentCoreGeneration, ctrl.CaptureCurrentDesiredSnapshot(), isEn: true, out _, out _));

            // Topology change (MixedPort changed) skips hot-reload and restarts once inside a single outer lifecycle guard
            steps.Clear();
            var entryBeforeTopo = ctrl.Runtime.LifecycleEntryCount;
            var reloadBeforeTopo = ctrl.Runtime.HotReloadCallCount;
            var genBeforeTopo = ctrl.CurrentCoreGeneration;
            ctrl.Store.UpdateSettings(s => s.MixedPort = 17899);

            await ctrl.RestartCoreIfRunningAsync();

            Assert.Equal(["stop", "start"], steps);
            Assert.Equal(entryBeforeTopo + 1, ctrl.Runtime.LifecycleEntryCount);
            Assert.Equal(reloadBeforeTopo, ctrl.Runtime.HotReloadCallCount);
            Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);
            Assert.Equal(17899, ctrl.Runtime.RunningTopology?.Mixed);
            Assert.False(ctrl.Runtime.IsSameRunningGeneration(genBeforeTopo));
            Assert.True(ctrl.Runtime.IsSameRunningGeneration(ctrl.CurrentCoreGeneration));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task RuntimeService_LiveRestPatchesAndCancellation_SkipLifecycleUnlessFallbackAndNeverLeakSemaphores()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-rt-livepatch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var failNextPatch = 0;
        var delayNextPatch = 0;
        var patchDelayEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var patchDelayRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var patchCount = 0;
        var selectCount = 0;
        var reloadCount = 0;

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
                            if (firstLine.StartsWith("PATCH /configs ", StringComparison.Ordinal))
                            {
                                Interlocked.Increment(ref patchCount);
                                if (Interlocked.Exchange(ref delayNextPatch, 0) == 1)
                                {
                                    patchDelayEntered.TrySetResult();
                                    await patchDelayRelease.Task.WaitAsync(serverCts.Token);
                                }
                                if (Interlocked.Exchange(ref failNextPatch, 0) == 1)
                                {
                                    await WriteHttpResponseAsync(
                                        client, stream, 500, "Internal Server Error", """{"message":"patch failed"}""", serverCts.Token);
                                    return;
                                }
                            }
                            else if (firstLine.StartsWith("PUT /proxies/", StringComparison.Ordinal))
                            {
                                Interlocked.Increment(ref selectCount);
                            }
                            else if (firstLine.StartsWith("PUT /configs?force=true ", StringComparison.Ordinal))
                            {
                                Interlocked.Increment(ref reloadCount);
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
            var proxyBackend = new MockSystemProxyBackend();
            using var ctrl = new DartController(tempDir, bundledBinDirectory: tempDir, proxyBackend: proxyBackend);
            ctrl.Store.UpdateSettings(s => { s.EnableTun = true; s.ClashApiPort = port; });
            ctrl.Store.SaveSubscription(CreateSimpleRuntimeSub(), makeActiveIfNone: true);
            ctrl.AttachMockRunningCoreForTest(apiPort: port, initTopology: true);

            var lifecycle0 = ctrl.Runtime.LifecycleEntryCount;
            var livePatch0 = ctrl.Runtime.LivePatchCallCount;

            // 1. All 4 live REST patches (SelectProxy, PatchMode, PatchLogLevel, PatchTunMtu) skip CoreLifecycleLane
            await ctrl.SelectNodeAsync("HK-01");
            await ctrl.SetClashModeAsync("direct");
            await ctrl.SetClashModeAsync("global");
            await ctrl.SetLogLevelAsync("debug");
            var mtuHot = await ctrl.SetTunMtuAsync(1400);

            Assert.True(mtuHot);
            Assert.Equal(1400, ctrl.Runtime.RunningTopology?.Mtu);
            Assert.Equal(lifecycle0, ctrl.Runtime.LifecycleEntryCount);
            Assert.True(ctrl.Runtime.LivePatchCallCount - livePatch0 >= 6);
            Assert.True(Volatile.Read(ref selectCount) >= 2);
            Assert.True(Volatile.Read(ref patchCount) >= 4);
            Assert.Equal(0, Volatile.Read(ref reloadCount));
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);

            // 2. Failing live patch escalates ONCE into CoreLifecycleLane fallback
            Volatile.Write(ref failNextPatch, 1);
            await ctrl.SetLogLevelAsync("warning");
            Assert.Equal(lifecycle0 + 1, ctrl.Runtime.LifecycleEntryCount);
            Assert.Equal(1, Volatile.Read(ref reloadCount));
            Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);
            Assert.False(ctrl.Runtime.IsLifecycleBusy);

            // 3. Cancellation mid-flight on RoutingSelectionLane stops operation cleanly without leaking semaphore
            Volatile.Write(ref delayNextPatch, 1);
            using var routeCancelCts = new CancellationTokenSource();
            var cancelledModeTask = ctrl.SetClashModeAsync("rule", routeCancelCts.Token);
            await patchDelayEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            routeCancelCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledModeTask);
            patchDelayRelease.TrySetResult();

            Assert.False(ctrl.Operations.IsLaneBusy(DartController.RoutingSelectionLane));
            Assert.Equal("global", ctrl.Store.CurrentClashMode);
            await ctrl.SetClashModeAsync("rule");
            Assert.Equal("rule", ctrl.Store.CurrentClashMode);
            Assert.False(ctrl.Operations.IsLaneBusy(DartController.RoutingSelectionLane));

            // 4. Cancellation mid-flight on CoreLifecycleLane releases semaphore cleanly so next lifecycle op succeeds
            var lifeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var lifeCancelCts = new CancellationTokenSource();
            var cancelledLifeTask = ctrl.Runtime.RunLifecycleAsync(async ct =>
            {
                lifeEntered.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }, lifeCancelCts.Token);
            await lifeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(ctrl.Runtime.IsLifecycleBusy);
            lifeCancelCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledLifeTask);

            Assert.False(ctrl.Runtime.IsLifecycleBusy);
            Assert.False(ctrl.Runtime.IsInLifecycleLane);
            var ranAfterCancel = false;
            await ctrl.Runtime.RunLifecycleAsync(_ => { ranAfterCancel = true; return Task.CompletedTask; });
            Assert.True(ranAfterCancel);
            Assert.False(ctrl.Runtime.IsLifecycleBusy);
        }
        finally
        {
            patchDelayRelease.TrySetResult();
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RestoreBackup_Issue21_SixCellMatrix_EntryPointParity_EmptyStoreGuards_AndMalformedTokens()
    {
        var emptyHealthyObs = MakeUnifiedObs(
            currentActiveSubId: null,
            activeRead: ResourceReadState.NotApplicable,
            currentActiveConfigHash: null,
            allProtectedPresent: true,
            isCoreRunning: false,
            appliedProfileId: null,
            appliedConfigHash: null,
            appliedEnableTun: null,
            hasEffectiveProfile: false,
            isStoreTrulyEmpty: true,
            backupPayloadFilesHealthy: true);

        // 1. All 6 cells ({ "empty-store", "wrong-revision", "" } x { RecoveryRequired, CommittedIndex }) x all 3 entry points
        var matrix = new (string? TargetRev, string Phase, StartupRecoveryDecisionKind ExpectedKind, bool ExpectedComplete)[]
        {
            ("empty-store", "RecoveryRequired", StartupRecoveryDecisionKind.CompleteVerified, true),
            ("empty-store", "CommittedIndex", StartupRecoveryDecisionKind.CompleteVerified, true),
            ("wrong-revision", "RecoveryRequired", StartupRecoveryDecisionKind.KeepRecoveryRequired, false),
            ("wrong-revision", "CommittedIndex", StartupRecoveryDecisionKind.KeepRecoveryRequired, false),
            ("", "RecoveryRequired", StartupRecoveryDecisionKind.KeepRecoveryRequired, false),
            ("", "CommittedIndex", StartupRecoveryDecisionKind.KeepRecoveryRequired, false),
            (null, "RecoveryRequired", StartupRecoveryDecisionKind.KeepRecoveryRequired, false),
            (null, "CommittedIndex", StartupRecoveryDecisionKind.KeepRecoveryRequired, false),
        };

        var entryPoints = new[] { RecoveryEntryPoint.Startup, RecoveryEntryPoint.RuntimeApplySuccess, RecoveryEntryPoint.ManualRetry };
        foreach (var (rev, phase, expectedKind, expectedComplete) in matrix)
        {
            var rec = new PendingTransactionRecord
            {
                TransactionId = $"tx-21-{phase}-{rev ?? "null"}",
                OperationType = "RestoreBackup",
                TargetValue = null,
                TargetRevision = rev,
                Phase = phase,
                RequiresActiveProfile = false
            };
            var verdicts = entryPoints.Select(ep => RecoveryEvaluator.Evaluate(rec, emptyHealthyObs, ep)).ToArray();
            foreach (var (ep, dec) in entryPoints.Zip(verdicts))
            {
                Assert.True(dec.Kind == expectedKind, $"rev='{rev ?? "<null>"}' phase={phase} ep={ep} expected {expectedKind} got {dec.Kind}");
                Assert.Equal(expectedComplete, dec.ShouldCompleteJournal);
                if (ep == RecoveryEntryPoint.RuntimeApplySuccess) Assert.False(dec.ShouldCleanTempFiles);
                if (string.IsNullOrWhiteSpace(rev))
                {
                    Assert.Contains("missing target revision", dec.DiagnosticMessageEn ?? "", StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("缺少目标版本", dec.DiagnosticMessageZh ?? "", StringComparison.Ordinal);
                }
            }
            // Identical completion verdicts across all 3 entry points
            Assert.Equal(verdicts[0].Kind, verdicts[1].Kind);
            Assert.Equal(verdicts[0].Kind, verdicts[2].Kind);
            Assert.Equal(verdicts[0].ShouldCompleteJournal, verdicts[1].ShouldCompleteJournal);
            Assert.Equal(verdicts[0].ShouldCompleteJournal, verdicts[2].ShouldCompleteJournal);
        }

        // 2. "empty-store" MUST be rejected when non-subscription data exists (IsStoreTrulyEmpty=false) or core/files/proxy/TUN fail
        var emptyStoreBlockers = new (string Label, RecoveryObservation Obs)[]
        {
            ("NotTrulyEmpty_CustomNodesOrRulesPresent", emptyHealthyObs with { IsStoreTrulyEmpty = false }),
            ("HasEffectiveProfile", emptyHealthyObs with { HasEffectiveProfile = true, IsStoreTrulyEmpty = false }),
            ("PayloadFilesUnhealthy", emptyHealthyObs with { BackupPayloadFilesHealthy = false }),
            ("MissingProtectedFile", emptyHealthyObs with { AllProtectedFilesPresent = false, MissingProtectedFile = "p.json" }),
            ("CoreStillRunning", emptyHealthyObs with { IsCoreRunning = true }),
            ("TunAndProxyConflict", emptyHealthyObs with { CurrentEnableTun = true, SystemProxyOn = true }),
            ("UnhealedSystemProxy", emptyHealthyObs with { SystemProxyHealedOk = false }),
            ("ActiveSubStillPresent", emptyHealthyObs with { CurrentActiveSubId = "sub-leftover", ActiveProfileReadState = ResourceReadState.Readable, IsStoreTrulyEmpty = false }),
        };
        foreach (var (label, badObs) in emptyStoreBlockers)
        {
            foreach (var phase in new[] { "RecoveryRequired", "CommittedIndex" })
            {
                var rec = new PendingTransactionRecord
                {
                    TransactionId = $"tx-empty-reject-{label}-{phase}",
                    OperationType = "RestoreBackup",
                    TargetValue = null,
                    TargetRevision = "empty-store",
                    Phase = phase,
                    RequiresActiveProfile = false
                };
                foreach (var ep in entryPoints)
                {
                    var dec = RecoveryEvaluator.Evaluate(rec, badObs, ep);
                    Assert.True(dec.Kind == StartupRecoveryDecisionKind.KeepRecoveryRequired,
                        $"{label} ({phase}/{ep}) must keep recovery, got {dec.Kind}");
                    Assert.False(dec.ShouldCompleteJournal);
                }
            }
        }

        // 3. Unknown / malformed non-empty TargetRevision ALWAYS KeepRecoveryRequired across ApplyingExternal, CommittedIndex, RecoveryRequired
        const string validSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var prevMatchObs = MakeUnifiedObs(
            currentActiveSubId: "sub-prev",
            activeRead: ResourceReadState.Readable,
            currentActiveConfigHash: validSha,
            isCoreRunning: false,
            appliedProfileId: null,
            appliedConfigHash: null,
            appliedEnableTun: null,
            hasEffectiveProfile: true);
        var invalidTokens = new (string? TargetVal, string TargetRev)[]
        {
            (null, "wrong-revision"),
            ("sub-target", "wrong-revision"),
            (null, "bm2:s=0123456789abcdef0123;p=0123456789abcdef0123;n=0123456789abcdef0123;l=0123456789abcdef0123;r=0123456789abcdef0123;f=0123456789abcdef0123"),
            ("sub-target", "bm1:s=0123456789abcdef0123;p=0123456789abcdef0123"), // truncated
            ("sub-target", "bm1:s=zzzzzzzzzzzzzzzzzzzz;p=0123456789abcdef0123;n=0123456789abcdef0123;l=0123456789abcdef0123;r=0123456789abcdef0123;f=0123456789abcdef0123"),
            (null, validSha), // legacy 64-hex MUST be rejected when TargetValue is blank
        };
        foreach (var (tVal, badRev) in invalidTokens)
        {
            foreach (var phase in new[] { "ApplyingExternal", "CommittedIndex", "RecoveryRequired" })
            {
                var rec = new PendingTransactionRecord
                {
                    TransactionId = $"tx-bad-{phase}",
                    OperationType = "RestoreBackup",
                    PreviousValue = "sub-prev",
                    PreviousRevision = validSha,
                    TargetValue = tVal,
                    TargetRevision = badRev,
                    Phase = phase,
                    RequiresActiveProfile = tVal != null
                };
                foreach (var ep in entryPoints)
                {
                    var dec = RecoveryEvaluator.Evaluate(rec, prevMatchObs, ep);
                    Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, dec.Kind);
                    Assert.False(dec.ShouldCompleteJournal);
                    Assert.False(dec.CanRetry);
                }
                Assert.False(RecoveryEvaluator.CanRetryRestoreBackupApply(rec, prevMatchObs));
            }
        }

        // 4. ApplyingExternal with empty TargetRevision still honors intact PreviousValue + PreviousRevision baseline
        var legacyApplyingEmpty = new PendingTransactionRecord
        {
            TransactionId = "tx-legacy-applying-empty",
            OperationType = "RestoreBackup",
            PreviousValue = "sub-prev",
            PreviousRevision = validSha,
            TargetValue = "sub-target",
            TargetRevision = "",
            Phase = "ApplyingExternal",
            RequiresActiveProfile = true
        };
        Assert.Equal(StartupRecoveryDecisionKind.CleanTempAndComplete,
            RecoveryEvaluator.Evaluate(legacyApplyingEmpty, prevMatchObs, RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(legacyApplyingEmpty, prevMatchObs with { CurrentActiveConfigHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" }, RecoveryEntryPoint.Startup).Kind);

        // 5. Legacy 64-hex active-sub record verifies with explicit partial-scope note and enforces proxy/TUN + runtime
        var legacyActiveRec = new PendingTransactionRecord
        {
            TransactionId = "tx-legacy-64hex",
            OperationType = "RestoreBackup",
            TargetValue = "sub-1",
            TargetRevision = validSha,
            Phase = "RecoveryRequired",
            RequiresActiveProfile = true
        };
        var legacyGoodObs = MakeUnifiedObs(
            currentActiveSubId: "sub-1",
            activeRead: ResourceReadState.Readable,
            currentActiveConfigHash: validSha,
            isCoreRunning: true,
            appliedProfileId: "sub-1",
            appliedConfigHash: validSha,
            appliedEnableTun: false,
            currentEnableTun: false,
            systemProxyOn: false,
            backupPayloadFilesHealthy: true);
        foreach (var ep in entryPoints)
        {
            var dec = RecoveryEvaluator.Evaluate(legacyActiveRec, legacyGoodObs, ep);
            Assert.Equal(StartupRecoveryDecisionKind.CompleteVerified, dec.Kind);
            Assert.True(dec.ShouldCompleteJournal);
            Assert.Contains("non-active backup sections were not verified", dec.DiagnosticMessageEn ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Contains("未核验非活动备份数据", dec.DiagnosticMessageZh ?? "", StringComparison.Ordinal);
        }
        Assert.True(RecoveryEvaluator.CanRetryRestoreBackupApply(legacyActiveRec, legacyGoodObs));
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(legacyActiveRec, legacyGoodObs with { CurrentEnableTun = true, SystemProxyOn = true, AppliedEnableTun = true }, RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(legacyActiveRec, legacyGoodObs with { AppliedEnableTun = true }, RecoveryEntryPoint.Startup).Kind);
        Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired,
            RecoveryEvaluator.Evaluate(legacyActiveRec, legacyGoodObs with { BackupPayloadFilesHealthy = false }, RecoveryEntryPoint.Startup).Kind);
    }

    [Fact]
    public void BackupManifestVerifier_TokenFormat_CanonicalDeterminism_AndSectionDiagnostics()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-bm1-unit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. Parser accepts exact 141-char bm1 token and rejects invalid/truncated/bm2 forms
            var store = new AppStore(tempDir);
            var emptySnap = BackupManifestVerifier.ComputeFromStore(store);
            Assert.True(emptySnap.PayloadFilesHealthy);
            Assert.True(emptySnap.IsStoreTrulyEmpty);
            Assert.NotNull(emptySnap.Manifest);
            var emptyTok = emptySnap.ManifestToken!;
            Assert.Equal(BackupManifestVerifier.ManifestTokenLength, emptyTok.Length);
            Assert.StartsWith("bm1:", emptyTok, StringComparison.Ordinal);
            Assert.True(BackupManifestVerifier.TryParse(emptyTok, out var parsedEmpty));
            Assert.Equal(emptySnap.Manifest, parsedEmpty);
            Assert.Equal(emptySnap.Manifest, BackupManifestVerifier.ComputeExpectedForSnapshot(store.ExportSnapshot()));

            // Journal SanitizeValue passes bm1 token completely untouched
            var journal = new TransactionJournal(tempDir);
            var jRec = journal.Begin("RestoreBackup", null, emptyTok, null, "ApplyingExternal",
                previousRevision: emptyTok, targetRevision: emptyTok);
            Assert.Equal(emptyTok, jRec.TargetRevision);
            Assert.Equal(emptyTok, jRec.PreviousRevision);
            journal.Complete(jRec.TransactionId);

            Assert.False(BackupManifestVerifier.TryParse(null, out _));
            Assert.False(BackupManifestVerifier.TryParse("", out _));
            Assert.False(BackupManifestVerifier.TryParse("empty-store", out _));
            Assert.False(BackupManifestVerifier.TryParse("bm2:" + emptyTok[4..], out _));
            Assert.False(BackupManifestVerifier.TryParse(emptyTok[..^1], out _));
            Assert.False(BackupManifestVerifier.TryParse(emptyTok + "0", out _));
            Assert.False(BackupManifestVerifier.TryParse(emptyTok.Replace("s=", "x="), out _));
            Assert.False(BackupManifestVerifier.TryParse(emptyTok[..6] + "g" + emptyTok[7..], out _));

            // 2. Canonical determinism across transient timestamps, revisions, subscription order, dict insertion order, and ReplaceSnapshot re-staging
            var snapA = new BackupData
            {
                ActiveSub = "sub-a",
                Selected = "Node-A1",
                Settings = new AppSettings
                {
                    MixedPort = 7891, ClashApiPort = 9091, EnableDnsOverride = true,
                    DnsRemote = "https://8.8.8.8/dns-query", DnsLocal = "https://223.5.5.5/dns-query",
                    SmartRegions = ["US", "JP", "SG"],
                    TunBypassCidrs = ["10.0.0.1/24", "192.168.1.5/24"],
                    TunBypassProcesses = ["steam.exe", "discord.exe"],
                    TunBypassDomains = ["https://Example.COM/path", "corp.local."],
                    RuleOverrides = new Dictionary<string, string>(StringComparer.Ordinal) { ["z"] = "direct", ["a"] = "proxy" },
                    RuleGroupSelections = new Dictionary<string, string>(StringComparer.Ordinal) { ["g2"] = "HK", ["g1"] = "JP" }
                },
                Subscriptions =
                [
                    new HydratedSubscription
                    {
                        Id = "sub-b", Name = "Beta", Url = "https://example.test/b", Format = "clash",
                        AutoUpdateMinutes = 120, UpdateViaProxy = true, UpdatedAt = 111111, AutoUpdateLastAttemptAt = 222222,
                        ObjectGeneration = 5, MetadataRevision = 9, SourceRevision = 4, ContentRevision = 7,
                        Nodes = [new ProxyNode { Name = "B-1", Type = "socks5", Server = "127.0.0.1", Port = 1082 }],
                        FallbackNodes = [new FallbackNodeEntry { Name = "B-1", Fingerprint = "fp-b1" }],
                        UserInfo = new SubscriptionUserInfo { Upload = 10, Download = 20, Total = 100, Expire = 9999 },
                        Raw = "proxies:\n  - { name: B-1, type: socks5, server: 127.0.0.1, port: 1082 }\n"
                    },
                    new HydratedSubscription
                    {
                        Id = "sub-a", Name = "Alpha", Url = "https://example.test/a", Format = "clash",
                        UpdatedAt = 333333, ObjectGeneration = 2,
                        Nodes = [new ProxyNode { Name = "A-1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }],
                        Raw = "proxies:\n  - { name: A-1, type: socks5, server: 127.0.0.1, port: 1081 }\n"
                    }
                ],
                CustomNodes =
                [
                    new CustomNodeRecord
                    {
                        Id = "cn-1", Enabled = true, UpdatedAt = 444444,
                        Node = new ProxyNode { Name = "CN-1", Type = "socks5", Server = "127.0.0.1", Port = 2081 }
                    }
                ],
                LocalRules =
                [
                    new LocalRuleRecord { Id = "lr-1", Name = "Rule 1", Mode = "structured", MatchType = "domain_suffix", Target = "direct", Values = ["example.org"], Enabled = true },
                    new LocalRuleRecord { Id = "lr-2", Name = "Rule 2", Mode = "text", Rules = ["DOMAIN,api.test,PROXY"], Enabled = true }
                ],
                CustomRuleSets =
                [
                    new HydratedCustomRuleSet
                    {
                        Id = "crs-1", Name = "CRS 1", Url = "https://example.test/r.txt", Target = "reject",
                        Enabled = true, AutoUpdateMinutes = 60, UpdatedAt = 555555, Error = "transient-err",
                        ObjectGeneration = 8, ContentRevision = 3,
                        Rules = ["DOMAIN-SUFFIX,ads.example,REJECT", "DOMAIN,tracker.example,REJECT"]
                    }
                ]
            };

            // Same logical data with reversed subscription order, reversed dict insertion order, different transient timestamps/revisions/errors
            var snapAEquivalent = new BackupData
            {
                ActiveSub = "sub-a",
                Selected = "Node-A1",
                Settings = new AppSettings
                {
                    MixedPort = 7891, ClashApiPort = 9091, EnableDnsOverride = true,
                    DnsRemote = "https://8.8.8.8/dns-query", DnsLocal = "https://223.5.5.5/dns-query",
                    SmartRegions = ["sg", "us", "jp"],
                    TunBypassCidrs = ["10.0.0.0/24", "192.168.1.0/24"],
                    TunBypassProcesses = ["steam.exe", "discord.exe"],
                    TunBypassDomains = ["example.com", "corp.local"],
                    RuleOverrides = new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "proxy", ["z"] = "direct" },
                    RuleGroupSelections = new Dictionary<string, string>(StringComparer.Ordinal) { ["g1"] = "JP", ["g2"] = "HK" }
                },
                Subscriptions = [snapA.Subscriptions[1].Clone(true), snapA.Subscriptions[0].Clone(true)],
                CustomNodes = [new CustomNodeRecord { Id = "cn-1", Enabled = true, UpdatedAt = 999999, Node = snapA.CustomNodes[0].Node.Clone() }],
                LocalRules = [snapA.LocalRules[0].Clone(), snapA.LocalRules[1].Clone()],
                CustomRuleSets =
                [
                    new HydratedCustomRuleSet
                    {
                        Id = "crs-1", Name = "CRS 1", Url = "https://example.test/r.txt", Target = "REJECT",
                        Enabled = true, AutoUpdateMinutes = 60, UpdatedAt = 888888, Error = null,
                        ObjectGeneration = 99, ContentRevision = 42,
                        Rules = ["DOMAIN-SUFFIX,ads.example,REJECT", "DOMAIN,tracker.example,REJECT"]
                    }
                ]
            };
            snapAEquivalent.Subscriptions[0].UpdatedAt = 777777;
            snapAEquivalent.Subscriptions[1].AutoUpdateLastAttemptAt = 888888;
            snapAEquivalent.Subscriptions[1].ObjectGeneration = 55;

            var expA = BackupManifestVerifier.ComputeExpectedForSnapshot(snapA);
            var expAEquiv = BackupManifestVerifier.ComputeExpectedForSnapshot(snapAEquivalent);
            Assert.Equal(expA, expAEquiv);

            // ReplaceSnapshot stages fresh filenames/generations/timestamps; on-disk manifest MUST match expected bit-for-bit!
            store.ReplaceSnapshot(snapA);
            var diskSnap1 = BackupManifestVerifier.ComputeFromStore(store);
            Assert.True(diskSnap1.PayloadFilesHealthy);
            Assert.False(diskSnap1.IsStoreTrulyEmpty);
            Assert.Equal(expA, diskSnap1.Manifest);

            // Trigger lazy GetSubscription DnsChecked re-staging + second ReplaceSnapshot -> manifest remains 100% stable!
            _ = store.GetSubscription("sub-a");
            _ = store.GetSubscription("sub-b");
            var diskSnapAfterHydrate = BackupManifestVerifier.ComputeFromStore(store);
            Assert.True(diskSnapAfterHydrate.PayloadFilesHealthy);
            Assert.Equal(expA, diskSnapAfterHydrate.Manifest);

            store.ReplaceSnapshot(snapAEquivalent);
            var diskSnap2 = BackupManifestVerifier.ComputeFromStore(store);
            Assert.True(diskSnap2.PayloadFilesHealthy);
            Assert.Equal(expA, diskSnap2.Manifest);

            // 3. Local rules order swap changes ONLY localRules section!
            var swappedRules = snapA.LocalRules.ToList();
            (swappedRules[0], swappedRules[1]) = (swappedRules[1], swappedRules[0]);
            var snapSwapped = new BackupData
            {
                ActiveSub = snapA.ActiveSub, Selected = snapA.Selected, Settings = snapA.Settings.Clone(),
                Subscriptions = [.. snapA.Subscriptions.Select(s => s.Clone(true))],
                CustomNodes = [.. snapA.CustomNodes.Select(c => c.Clone())],
                LocalRules = swappedRules,
                CustomRuleSets = snapA.CustomRuleSets
            };
            var expSwapped = BackupManifestVerifier.ComputeExpectedForSnapshot(snapSwapped);
            Assert.Equal(["localRules"], BackupManifestVerifier.GetMismatchedSections(expA, expSwapped));

            // 4. RecoveryEvaluator reports exact mismatched section names in both EN and ZH
            var recManifest = new PendingTransactionRecord
            {
                TransactionId = "tx-bm1-mismatch",
                OperationType = "RestoreBackup",
                TargetValue = "sub-a",
                TargetRevision = expA.ToToken(),
                Phase = "RecoveryRequired",
                RequiresActiveProfile = true
            };
            var mismatchedObs = MakeUnifiedObs(
                currentActiveSubId: "sub-a",
                activeRead: ResourceReadState.Readable,
                currentActiveConfigHash: store.GetSubscriptionMetadata("sub-a")!.ConfigHash,
                appliedProfileId: "sub-a",
                appliedConfigHash: store.GetSubscriptionMetadata("sub-a")!.ConfigHash,
                actualBackupManifestToken: expSwapped.ToToken(),
                isStoreTrulyEmpty: false,
                backupPayloadFilesHealthy: true);
            var decMismatch = RecoveryEvaluator.Evaluate(recManifest, mismatchedObs, RecoveryEntryPoint.Startup);
            Assert.Equal(StartupRecoveryDecisionKind.KeepRecoveryRequired, decMismatch.Kind);
            Assert.Contains("localRules", decMismatch.DiagnosticMessageEn ?? "", StringComparison.Ordinal);
            Assert.Contains("localRules", decMismatch.DiagnosticMessageZh ?? "", StringComparison.Ordinal);
            Assert.False(RecoveryEvaluator.CanRetryRestoreBackupApply(recManifest, mismatchedObs));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DartCore_DirectoryAndNamespaceLayering_EnforcesStrictOneWayAcyclicDependencies()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? coreDir = null;
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Dart.Core");
            if (File.Exists(Path.Combine(dir.FullName, "Dart.sln")) && Directory.Exists(candidate))
            {
                coreDir = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(coreDir);

        var allowedByDir = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["Localization"] = new(["Localization"], StringComparer.Ordinal),
            ["Models"] = new(["Models"], StringComparer.Ordinal),
            ["Serialization"] = new(["Models", "Serialization"], StringComparer.Ordinal),
            ["Parsers"] = new(["Models", "Serialization", "Parsers"], StringComparer.Ordinal),
            ["Converter"] = new(["Models", "Serialization", "Parsers", "Converter"], StringComparer.Ordinal),
            ["Storage"] = new(["Models", "Serialization", "Parsers", "Converter", "Storage"], StringComparer.Ordinal),
            ["SystemIntegration"] = new(["Models", "Storage", "SystemIntegration"], StringComparer.Ordinal),
            ["Smart"] = new(["Models", "Smart"], StringComparer.Ordinal),
        };
        // Mathematically prove allowedByDir itself is a strict DAG (zero cycles via Kahn's topological sort).
        var indegree = allowedByDir.Keys.ToDictionary(static k => k, static _ => 0, StringComparer.Ordinal);
        var adj = allowedByDir.Keys.ToDictionary(static k => k, static _ => new List<string>(), StringComparer.Ordinal);
        foreach (var (node, deps) in allowedByDir)
        {
            foreach (var dep in deps)
            {
                if (dep.Equals(node, StringComparison.Ordinal)) continue;
                Assert.True(allowedByDir.ContainsKey(dep), $"Layer '{node}' references unknown lower layer '{dep}'.");
                adj[dep].Add(node);
                indegree[node]++;
            }
        }
        var topoQ = new Queue<string>(indegree.Where(static kv => kv.Value == 0).Select(static kv => kv.Key));
        var visitedCount = 0;
        while (topoQ.Count > 0)
        {
            var cur = topoQ.Dequeue();
            visitedCount++;
            foreach (var next in adj[cur])
                if (--indegree[next] == 0) topoQ.Enqueue(next);
        }
        Assert.Equal(allowedByDir.Count, visitedCount);

        var usingRefRegex = new Regex(
            @"(?m)^\s*(?:global\s+)?using\s+(?:static\s+)?(?:[A-Za-z_][A-Za-z0-9_]*\s*=\s*)?Dart\.Core\.([A-Za-z_][A-Za-z0-9_]*)\b",
            RegexOptions.CultureInvariant);
        var inlineRefRegex = new Regex(
            @"(?<!namespace\s+)(?<![A-Za-z0-9_])Dart\.Core\.([A-Za-z_][A-Za-z0-9_]*)\.",
            RegexOptions.CultureInvariant);
        var relativeSiblingRefRegex = new Regex(
            @"(?<!namespace\s+)(?<![A-Za-z0-9_.])(Localization|Models|Serialization|Parsers|Converter|Storage|SystemIntegration|Smart|Runtime|Services)\.[A-Z][A-Za-z0-9_]*",
            RegexOptions.CultureInvariant);
        var controllerRefRegex = new Regex(@"\bDartController\.", RegexOptions.CultureInvariant);

        var csFiles = Directory.EnumerateFiles(coreDir!, "*.cs", SearchOption.AllDirectories)
            .Where(p =>
            {
                var rel = Path.GetRelativePath(coreDir!, p);
                var segs = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return !segs.Any(s => s.Equals("bin", StringComparison.OrdinalIgnoreCase)
                    || s.Equals("obj", StringComparison.OrdinalIgnoreCase));
            })
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Assert.NotEmpty(csFiles);

        List<string> violations = [];
        HashSet<string> nonServicesReferencingServices = new(StringComparer.Ordinal);
        var controllerRel = Path.Combine("Runtime", "DartController.cs");
        static bool IsControllerSlice(string relPath)
        {
            var fileName = Path.GetFileName(relPath);
            var dirName = Path.GetDirectoryName(relPath);
            return string.Equals(dirName, "Runtime", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(fileName, "DartController.cs", StringComparison.OrdinalIgnoreCase)
                    || (fileName.StartsWith("DartController.", StringComparison.OrdinalIgnoreCase)
                        && fileName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)));
        }
        var foundController = false;

        foreach (var file in csFiles)
        {
            var rel = Path.GetRelativePath(coreDir!, file);
            var segs = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var stripped = StripCSharpComments(File.ReadAllText(file));

            HashSet<string> refs = new(StringComparer.Ordinal);
            foreach (Match m in usingRefRegex.Matches(stripped)) refs.Add(m.Groups[1].Value);
            foreach (Match m in inlineRefRegex.Matches(stripped)) refs.Add(m.Groups[1].Value);
            foreach (Match m in relativeSiblingRefRegex.Matches(stripped)) refs.Add(m.Groups[1].Value);

            if (segs.Length == 1)
            {
                if (!segs[0].Equals("AssemblyInfo.cs", StringComparison.OrdinalIgnoreCase))
                    violations.Add($"{rel}: unexpected root-level source file outside a layered directory.");
                if (refs.Contains("Services"))
                    nonServicesReferencingServices.Add(rel);
                continue;
            }

            var subDir = segs[0];
            var expectedNs = new Regex(
                $@"(?m)^\s*namespace\s+Dart\.Core\.{Regex.Escape(subDir)}\s*;",
                RegexOptions.CultureInvariant);
            if (!expectedNs.IsMatch(stripped))
                violations.Add($"{rel}: missing expected 'namespace Dart.Core.{subDir};' declaration.");

            if (!subDir.Equals("Services", StringComparison.Ordinal) && refs.Contains("Services") && !IsControllerSlice(rel))
                nonServicesReferencingServices.Add(rel);

            if (allowedByDir.TryGetValue(subDir, out var allowed))
            {
                foreach (var target in refs.OrderBy(static r => r, StringComparer.Ordinal))
                    if (!allowed.Contains(target))
                        violations.Add($"{rel}: forbidden reference to Dart.Core.{target} from {subDir}.");
            }
            else if (subDir.Equals("Runtime", StringComparison.Ordinal))
            {
                if (IsControllerSlice(rel))
                {
                    if (rel.Equals(controllerRel, StringComparison.OrdinalIgnoreCase)) foundController = true;
                }
                else
                {
                    if (refs.Contains("Services"))
                        violations.Add($"{rel}: Runtime engine file must not reference Dart.Core.Services.");
                    if (controllerRefRegex.IsMatch(stripped))
                        violations.Add($"{rel}: Runtime engine file must not reference DartController.");
                }
            }
            else if (subDir.Equals("Services", StringComparison.Ordinal))
            {
                if (controllerRefRegex.IsMatch(stripped))
                    violations.Add($"{rel}: Services file must not reference DartController.");
            }
            else
            {
                violations.Add($"{rel}: unrecognized Dart.Core subdirectory '{subDir}'.");
            }
        }

        Assert.True(foundController, "Expected Runtime\\DartController.cs to exist.");
        Assert.Empty(nonServicesReferencingServices);
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));

        var repoRoot = Path.GetFullPath(Path.Combine(coreDir!, "..", ".."));
        var cliCsproj = Path.Combine(repoRoot, "src", "Dart.Cli", "Dart.Cli.csproj");
        Assert.True(File.Exists(cliCsproj), $"Expected {cliCsproj} to exist.");
        Assert.DoesNotContain("<ProjectReference", File.ReadAllText(cliCsproj), StringComparison.OrdinalIgnoreCase);
    }

    private static string StripCSharpComments(string src)
    {
        var sb = new StringBuilder(src.Length);
        var i = 0;
        while (i < src.Length)
        {
            var c = src[i];
            if (c == '/' && i + 1 < src.Length && src[i + 1] == '/')
            {
                i += 2;
                while (i < src.Length && src[i] != '\n' && src[i] != '\r') i++;
                continue;
            }
            if (c == '/' && i + 1 < src.Length && src[i + 1] == '*')
            {
                i += 2;
                sb.Append(' ');
                while (i + 1 < src.Length && !(src[i] == '*' && src[i + 1] == '/'))
                {
                    if (src[i] == '\n') sb.Append('\n');
                    i++;
                }
                i = Math.Min(src.Length, i + 2);
                continue;
            }
            if ((c == '@' && i + 1 < src.Length && src[i + 1] == '"')
                || (c == '@' && i + 2 < src.Length && src[i + 1] == '$' && src[i + 2] == '"')
                || (c == '$' && i + 2 < src.Length && src[i + 1] == '@' && src[i + 2] == '"'))
            {
                var qIdx = src.IndexOf('"', i);
                sb.Append(src, i, qIdx - i + 1);
                i = qIdx + 1;
                while (i < src.Length)
                {
                    sb.Append(src[i]);
                    if (src[i] == '"')
                    {
                        if (i + 1 < src.Length && src[i + 1] == '"') { sb.Append('"'); i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
                continue;
            }
            if (c == '"')
            {
                var quoteCount = 0;
                while (i + quoteCount < src.Length && src[i + quoteCount] == '"') quoteCount++;
                if (quoteCount >= 3)
                {
                    sb.Append(src, i, quoteCount);
                    i += quoteCount;
                    while (i < src.Length)
                    {
                        if (src[i] == '"')
                        {
                            var run = 0;
                            while (i + run < src.Length && src[i + run] == '"') run++;
                            sb.Append(src, i, run);
                            i += run;
                            if (run >= quoteCount) break;
                            continue;
                        }
                        sb.Append(src[i++]);
                    }
                    continue;
                }
                sb.Append(src[i++]);
                while (i < src.Length)
                {
                    var ch = src[i++];
                    sb.Append(ch);
                    if (ch == '\\' && i < src.Length) sb.Append(src[i++]);
                    else if (ch == '"') break;
                }
                continue;
            }
            if (c == '\'')
            {
                sb.Append(src[i++]);
                while (i < src.Length)
                {
                    var ch = src[i++];
                    sb.Append(ch);
                    if (ch == '\\' && i < src.Length) sb.Append(src[i++]);
                    else if (ch == '\'') break;
                }
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }
}
