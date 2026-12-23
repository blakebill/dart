using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Smart;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Xunit;

namespace Dart.Tests;

public sealed class SecurityAndSmartV2AuditTests : IDisposable
{
    private readonly string _tempDir;

    public SecurityAndSmartV2AuditTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dart-sec-smartv2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void ClashYamlParser_NonMergeAliasBomb_RejectedByGlobalNodeBudget()
    {
        // Classic billion-laughs-style YAML non-merge sequence alias amplification (8^7 = 2,097,152 leaves > 2,000,000 cap)
        const string yamlBomb = """
            proxies:
              - name: bomb
                type: ss
                server: 1.2.3.4
                port: 8388
                cipher: aes-256-gcm
                password: secret
                x-a: &a [1, 2, 3, 4, 5, 6, 7, 8]
                x-b: &b [*a, *a, *a, *a, *a, *a, *a, *a]
                x-c: &c [*b, *b, *b, *b, *b, *b, *b, *b]
                x-d: &d [*c, *c, *c, *c, *c, *c, *c, *c]
                x-e: &e [*d, *d, *d, *d, *d, *d, *d, *d]
                x-f: &f [*e, *e, *e, *e, *e, *e, *e, *e]
                x-g: &g [*f, *f, *f, *f, *f, *f, *f, *f]
                x-h: &h [*g, *g, *g, *g, *g, *g, *g, *g]
            """;

        var ex = Assert.Throws<InvalidDataException>(() => ClashYamlParser.Parse(yamlBomb));
        Assert.Contains("node budget", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ElevatedTunHelper_SecurityHardening_AclConfigValidationAndStagingAllowlist()
    {
        // 1. Service workdir ACL must NEVER grant BuiltinUsersSid read/access
        if (OperatingSystem.IsWindows())
        {
            var sec = ElevatedTunHelperServer.BuildProtectedWorkDirectorySecurity();
            var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .ToList();
            var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            Assert.DoesNotContain(rules, r => r.IdentityReference.Equals(usersSid));
            Assert.Contains(rules, r => r.IdentityReference.Equals(systemSid) && r.AccessControlType == AccessControlType.Allow);
            Assert.Contains(rules, r => r.IdentityReference.Equals(adminsSid) && r.AccessControlType == AccessControlType.Allow);
        }

        // 2. Service config validation blocks dangerous keys, non-loopback controller, and empty secret
        string[] forbiddenConfigs =
        [
            "mixed-port: 7890\nlisteners:\n  - name: evil\n    type: mixed\n    port: 9999\n",
            "mixed-port: 7890\nexternal-controller-tls: 127.0.0.1:9443\n",
            "mixed-port: 7890\nexternal-controller-unix: /tmp/evil.sock\n",
            "mixed-port: 7890\nexternal-controller-pipe: \\\\.\\pipe\\evil\n",
            "mixed-port: 7890\ngeox-url:\n  geoip: https://evil.example/geoip.dat\n",
            "mixed-port: 7890\nexternal-controller: 0.0.0.0:9090\nsecret: strong-token-123\n",
            "mixed-port: 7890\nexternal-controller: 127.0.0.1:9090\n",
            "mixed-port: 7890\nexternal-controller: 127.0.0.1:9090\nsecret: ''\n",
        ];
        foreach (var badYaml in forbiddenConfigs)
        {
            Assert.False(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(badYaml, out _, out var err),
                $"Expected forbidden service config to fail validation:\n{badYaml}");
            Assert.False(string.IsNullOrWhiteSpace(err));
        }

        const string validYaml = """
            mixed-port: 7890
            allow-lan: false
            external-controller: 127.0.0.1:9090
            secret: 8f9a7b6c5d4e3f2a1b0c9d8e7f6a5b4c
            proxies: []
            """;
        Assert.True(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(validYaml, out _, out var validErr), validErr);

        // 3. Staged service file allowlist blocks arbitrary untrusted DLLs and path traversal
        Assert.True(ElevatedTunHelperServer.IsAllowedStagedServiceFile("Dart.exe"));
        Assert.True(ElevatedTunHelperServer.IsAllowedStagedServiceFile("Dart.Core.dll"));
        Assert.True(ElevatedTunHelperServer.IsAllowedStagedServiceFile("Microsoft.UI.Xaml.dll"));
        Assert.True(ElevatedTunHelperServer.IsAllowedStagedServiceFile("vcruntime140_1.dll"));
        Assert.False(ElevatedTunHelperServer.IsAllowedStagedServiceFile("evil.dll"));
        Assert.False(ElevatedTunHelperServer.IsAllowedStagedServiceFile("version.dll"));
        Assert.False(ElevatedTunHelperServer.IsAllowedStagedServiceFile("..\\Dart.exe"));
        Assert.False(ElevatedTunHelperServer.IsAllowedStagedServiceFile("sub/Dart.Core.dll"));
        Assert.False(ElevatedTunHelperServer.IsAllowedStagedServiceFile(""));
    }

    [Fact]
    public async Task ToolboxService_PerLineLogRedaction_AndRealityRawProxySecretHarvesting()
    {
        var dir = Path.Combine(_tempDir, "toolbox-redact");
        var store = new AppStore(dir);
        var core = new CoreManager(store);
        using var api = new ClashApiClient();
        api.Configure(9090, "secret-api-token-xyz");

        var rawProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""
            {
              "name": "RawNode",
              "type": "vless",
              "server": "1.2.3.4",
              "port": 443,
              "uuid": "11111111-2222-3333-4444-555555555555",
              "obfs-password": "raw-salamander-secret-999",
              "reality-opts": {
                "public-key": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                "short-id": "0123456789abcdef"
              },
              "ws-opts": {
                "headers": {
                  "Authorization": "Bearer super-secret-header-token"
                }
              }
            }
            """)!;

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-sec",
            Name = "SecSub",
            Format = "clash",
            Nodes =
            [
                new ProxyNode
                {
                    Name = "RealityNode",
                    Type = "vless",
                    Server = "2.3.4.5",
                    Port = 443,
                    Uuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                    Reality = new RealityOptions
                    {
                        PublicKey = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB",
                        ShortId = "fedcba9876543210"
                    }
                },
                new ProxyNode
                {
                    Name = "RawNode",
                    Type = "vless",
                    Server = "1.2.3.4",
                    Port = 443,
                    RawProxy = rawProxy
                }
            ]
        });

        var toolbox = new ToolboxService(store, core, api,
            () => Task.FromResult((new HydratedSubscription(), new BuiltCoreConfig())));
        var sample = string.Join('\n',
            "line1 pk=BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB sid=fedcba9876543210",
            "line2 obfs=raw-salamander-secret-999 hdr=Bearer super-secret-header-token",
            "line3 rawpk=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA rawsid=0123456789abcdef");
        var redacted = toolbox.RedactForExport(sample);
        Assert.DoesNotContain("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB", redacted);
        Assert.DoesNotContain("fedcba9876543210", redacted);
        Assert.DoesNotContain("raw-salamander-secret-999", redacted);
        Assert.DoesNotContain("Bearer super-secret-header-token", redacted);
        Assert.DoesNotContain("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", redacted);
        Assert.DoesNotContain("0123456789abcdef", redacted);

        // Diagnostic bundle must redact logs line-by-line so a URL query on line 1 never swallows line 2
        core.AppendGuiLog("fetch https://sub.example.com/api?token=abc12345&flag=1");
        core.AppendGuiLog("normal-second-line-must-survive");
        var bundlePath = Path.Combine(_tempDir, "diag-bundle.json");
        await toolbox.ExportDiagnosticBundleAsync(bundlePath, systemProxyOn: false);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(bundlePath));
        var exportedLines = doc.RootElement.GetProperty("logs").EnumerateArray()
            .Select(e => e.GetProperty("line").GetString() ?? "")
            .ToList();
        Assert.Contains(exportedLines, l => l.Contains("https://sub.example.com/api?<redacted>", StringComparison.Ordinal));
        Assert.DoesNotContain(exportedLines, l => l.Contains("token=abc12345", StringComparison.Ordinal));
        Assert.Contains(exportedLines, l => l.Contains("normal-second-line-must-survive", StringComparison.Ordinal));
    }

    private static byte[] BuildValidPeStub(byte marker)
    {
        var pe = new byte[512 * 1024];
        pe[0] = (byte)'M';
        pe[1] = (byte)'Z';
        pe[0x3C] = 0x80; // e_lfanew = 0x80 (little-endian)
        pe[0x80] = (byte)'P';
        pe[0x81] = (byte)'E';
        pe[0x82] = 0x00;
        pe[0x83] = 0x00;
        pe[0x100] = marker;
        return pe;
    }

    [Fact]
    public async Task RecoveryCoordinator_StartupReconcile_PreservesPrevFilesUntilJournalRollbackCompletes()
    {
        var dir = Path.Combine(_tempDir, "recovery-order");
        var noBin = Path.Combine(_tempDir, "no-bin-rec");
        Directory.CreateDirectory(noBin);

        using var ctrl = new DartController(dir, bundledBinDirectory: noBin);
        Directory.CreateDirectory(ctrl.Core.FletchDirectory);

        // Both active fletch.exe (new) and fletch.exe.prev (good previous) are valid 512 KiB PEs.
        // If unjournaled .prev cleanup ran BEFORE TransactionJournal rollback, RestorePreviousCoreBinaryIfBroken()
        // would see a valid active PE and DELETE fletch.exe.prev, breaking the pending UpdateCoreBinary rollback.
        var goodBinary = BuildValidPeStub(0x42);
        var newBinary = BuildValidPeStub(0x99);
        var goodSha = FileUtils.Sha256Hex(goodBinary);
        var activeFletchPath = Path.Combine(ctrl.Core.FletchDirectory, AppConstants.FletchBinaryName);
        await File.WriteAllBytesAsync(ctrl.Core.FletchPreviousBinaryPath, goodBinary);
        await File.WriteAllTextAsync(ctrl.Core.FletchPreviousVersionMarkerPath, "0.22.0");
        await File.WriteAllBytesAsync(activeFletchPath, newBinary);
        await File.WriteAllTextAsync(ctrl.Core.FletchVersionMarkerPath, "0.22.1");

        // Record a pending UpdateCoreBinary RollingBack journal entry targeting the previous binary digest
        var journal = new TransactionJournal(dir);
        journal.Begin(
            operationType: "UpdateCoreBinary",
            resourceId: AppConstants.FletchBinaryName,
            previousValue: "0.22.0",
            targetValue: "0.22.1",
            phase: "RollingBack",
            previousRevision: $"sha256:{goodSha}",
            failureReason: "core-update-interrupted");

        await ctrl.ReconcileStartupConsistencyAsync();

        var restored = await File.ReadAllBytesAsync(activeFletchPath);
        Assert.Equal(goodBinary, restored);
        Assert.Equal("0.22.0", (await File.ReadAllTextAsync(ctrl.Core.FletchVersionMarkerPath)).Trim());
        Assert.Empty(journal.ListPending());
    }

    [Fact]
    public async Task ClashApiClient_SmartV2AndHaloEndpoints_DeserializeAndUnpinCleanly()
    {
        var requests = new List<(string Method, string Path, string Body)>();
        var deleteMode = 204; // First test 204 DELETE /proxies/{name}/smart/pin, then 404 fallback to PUT {"name":""}

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(10_000);

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                using (client)
                using (var ns = client.GetStream())
                {
                    var buf = new byte[8192];
                    var total = 0;
                    var headerEnd = -1;
                    while (total < buf.Length)
                    {
                        var n = await ns.ReadAsync(buf.AsMemory(total), serverCts.Token);
                        if (n <= 0) break;
                        total += n;
                        var cur = Encoding.UTF8.GetString(buf, 0, total);
                        headerEnd = cur.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (headerEnd >= 0) break;
                    }
                    if (headerEnd < 0) continue;
                    var rawReq = Encoding.UTF8.GetString(buf, 0, total);
                    var headerPart = rawReq[..headerEnd];
                    var reqLines = headerPart.Split("\r\n");
                    var parts = reqLines[0].Split(' ');
                    var method = parts[0];
                    var path = parts[1];
                    var contentLen = 0;
                    foreach (var line in reqLines.Skip(1))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                            && int.TryParse(line[15..].Trim(), out var cl))
                            contentLen = cl;
                    }
                    var bodyStartByte = Encoding.UTF8.GetByteCount(headerPart) + 4;
                    while (total - bodyStartByte < contentLen && total < buf.Length)
                    {
                        var n = await ns.ReadAsync(buf.AsMemory(total), serverCts.Token);
                        if (n <= 0) break;
                        total += n;
                    }
                    var body = contentLen > 0 && total >= bodyStartByte + contentLen
                        ? Encoding.UTF8.GetString(buf, bodyStartByte, contentLen)
                        : "";
                    lock (requests) requests.Add((method, path, body));

                    var (statusLine, respBody) = (method, path) switch
                    {
                        ("DELETE", var p) when p.EndsWith("/smart/pin", StringComparison.Ordinal) =>
                            deleteMode == 204 ? ("204 No Content", "") : ("404 Not Found", "{}"),
                        ("PUT", var p) when p.StartsWith("/proxies/", StringComparison.Ordinal) =>
                            ("204 No Content", ""),
                        ("GET", var p) when p.Contains("/smart?limit=", StringComparison.Ordinal) =>
                            ("200 OK", """{"group":"🧠 Smart","mode":"balanced","preferred":"","egressGeneration":4,"members":[{"tag":"HK-01","alive":true,"ewmaRttMs":45.2,"jitterMs":4.1,"throughputKbps":88000,"failureRate":0.0,"samples":10,"cost":0.15}],"buckets":[{"network":"tcp","bucket":"github.com","selected":"HK-01","ttlRemainingMs":510000}],"decisions":[{"sequence":9,"timestamp":1700000900,"group":"🧠 Smart","bucket":"github.com","rawHost":"github.com","network":"tcp","selected":"HK-01","reason":"initial"}]}"""),
                        ("GET", var p) when p.StartsWith("/smart/decisions", StringComparison.Ordinal) =>
                            ("200 OK", """{"groups":[{"name":"🧠 Smart","now":"HK-01"}],"decisions":[{"sequence":9,"timestamp":1700000900,"group":"🧠 Smart","bucket":"github.com","selected":"HK-01","reason":"initial"}]}"""),
                        ("GET", "/halo/health") =>
                            ("200 OK", """{"status":"ok","configGeneration":2,"egressGeneration":4,"tunActive":true,"activeQuicStreams":3,"activeH2Streams":1,"activeUdpSessions":2,"udpQueueDrops":0}"""),
                        ("GET", "/halo/stats") =>
                            ("200 OK", """{"protocol":"halo-v1","streams":{"framed":12,"passthroughSwitches":5,"rawSpliceSwitches":4,"fastStreams":3,"illegalFrameRejects":0},"bytes":{"framed":4096,"passthrough":8192,"rawSplice":16384,"fastStream":2048,"wireOverhead":256,"wireToPayloadRatio":1.01}}"""),
                        ("GET", "/halo/carriers") =>
                            ("200 OK", """{"totalDials":10,"carriers":[{"carrier":"quic","dials":7,"ok":7,"poolHits":5,"activeStreams":3}]}"""),
                        ("GET", "/halo/performance") =>
                            ("200 OK", """{"quicDial":{"count":7,"p50Ms":32.5,"p95Ms":64.0,"p99Ms":81.0},"quicZeroRttAccepted":4}"""),
                        _ => ("404 Not Found", "{}"),
                    };
                    var bodyBytes = Encoding.UTF8.GetBytes(respBody);
                    var resp = $"HTTP/1.1 {statusLine}\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                    var headBytes = Encoding.ASCII.GetBytes(resp);
                    await ns.WriteAsync(headBytes, serverCts.Token);
                    if (bodyBytes.Length > 0) await ns.WriteAsync(bodyBytes, serverCts.Token);
                    await ns.FlushAsync(serverCts.Token);
                }
            }
        });

        try
        {
            using var api = new ClashApiClient();
            api.Configure(port, "test-secret");

            var inspect = await api.GetSmartInspectAsync(AppConstants.SmartGroup, limit: 16);
            Assert.NotNull(inspect);
            Assert.Equal("balanced", inspect!.Mode);
            Assert.Equal("", inspect.Preferred);
            Assert.Single(inspect.Members);
            Assert.Equal("HK-01", inspect.Members[0].Tag);
            Assert.Single(inspect.Buckets);
            Assert.Single(inspect.Decisions);

            var decisions = await api.GetSmartDecisionsAsync(limit: 16);
            Assert.NotNull(decisions);
            Assert.Single(decisions!.Groups);
            Assert.Single(decisions.Decisions);

            var health = await api.GetHaloHealthAsync();
            Assert.NotNull(health);
            Assert.Equal("ok", health!.Status);
            Assert.Equal(3, health.ActiveQuicStreams);

            var stats = await api.GetHaloStatsAsync();
            Assert.NotNull(stats?.Streams);
            Assert.Equal(4, stats!.Streams!.RawSpliceSwitches);

            var carriers = await api.GetHaloCarriersAsync();
            Assert.NotNull(carriers);
            Assert.Equal(10, carriers!.TotalDials);
            Assert.Single(carriers.Carriers);

            var perf = await api.GetHaloPerformanceAsync();
            Assert.NotNull(perf?.QuicDial);
            Assert.Equal(4, perf!.QuicZeroRttAccepted);
            Assert.Equal(32.5, perf.QuicDial!.P50Ms);

            // Unpin via DELETE /proxies/{name}/smart/pin succeeds directly
            Assert.True(await api.UnpinSmartGroupAsync(AppConstants.SmartGroup));

            // Older core returning 404 on DELETE falls back to PUT {"name":""}
            deleteMode = 404;
            Assert.True(await api.UnpinSmartGroupAsync(AppConstants.SmartGroup));
            lock (requests)
            {
                Assert.Contains(requests, r => r.Method == "DELETE" && r.Path.EndsWith("/smart/pin", StringComparison.Ordinal));
                Assert.Contains(requests, r => r.Method == "PUT" && r.Body.Contains("\"name\":\"\"", StringComparison.Ordinal));
            }

            // SmartSelectionEngine projects member telemetry cleanly
            var engine = new SmartSelectionEngine(_tempDir);
            engine.UpdateFromKernelInspect(inspect);
            var q = engine.GetNodeQualities()["HK-01"];
            Assert.Equal("excellent", q.Level);
            Assert.Equal(88_000, q.ThroughputKbps);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public void AppStore_ScalarMutationsAndMvccExport_AvoidWriteAmplificationAndLockStalls()
    {
        var dir = Path.Combine(_tempDir, "store-opt");
        var store = new AppStore(dir);
        for (var i = 0; i < 200; i++)
        {
            store.SaveLocalRule(new LocalRuleRecord
            {
                Id = $"lr-{i}",
                Name = $"Rule {i}",
                Mode = "structured",
                MatchType = "domain_suffix",
                Values = [$"d{i}.example.com"],
                Target = "direct",
                Enabled = true
            });
        }
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-1",
            Name = "Sub 1",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "N1", Type = "ss", Server = "1.2.3.4", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }],
            Raw = "proxies:\n  - { name: N1, type: ss, server: 1.2.3.4, port: 8388, cipher: aes-256-gcm, password: pw }\n"
        });

        // 1. Idempotent LastRunning no-op does NOT bump StoreMutationVersion or touch disk
        store.LastRunning = true;
        var verAfterSet = store.StoreMutationVersion;
        store.LastRunning = true;
        Assert.Equal(verAfterSet, store.StoreMutationVersion);

        // 2. UpdateSettings uses TransactFast (CloneMs == 0) instead of deep-cloning 200 LocalRules
        AppStore.EnableTransactionTimingForTest = true;
        try
        {
            store.UpdateSettings(s => s.MixedPort = 7891);
            Assert.Equal(0.0, AppStore.LastTransactionTimingForTest.CloneMs);
            Assert.True(AppStore.LastTransactionTimingForTest.DiskWriteMs > 0);
        }
        finally
        {
            AppStore.EnableTransactionTimingForTest = false;
        }

        // 3. MVCC GetSubscription and ExportSnapshot hydrate outside lock and unpin cleanly
        var sub = store.GetSubscription("sub-1", includeRaw: true);
        Assert.NotNull(sub);
        Assert.Single(sub!.Nodes);
        Assert.Equal(0, store.PinnedSnapshotFileCount);

        var snap = store.ExportSnapshot();
        Assert.Single(snap.Subscriptions);
        Assert.Equal(200, snap.LocalRules.Count);
        Assert.Equal(0, store.PinnedSnapshotFileCount);
    }
}
