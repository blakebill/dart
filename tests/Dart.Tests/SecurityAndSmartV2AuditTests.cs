using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Localization;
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
                    await WriteHttpResponseAndDrainAsync(client, ns, statusLine, respBody, serverCts.Token);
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

    private sealed class NoOpSystemProxyBackend : ISystemProxyBackend
    {
        public ProxyRegistrySnapshot ReadSnapshot() => new();
        public void ApplyProxy(string server, string bypass) { }
        public void RestoreSnapshot(ProxyRegistrySnapshot snapshot) { }
        public void DisableIfServerMatches(string server) { }
    }

    private static string ResolveRepoBinDirectory()
    {
        for (var cur = new DirectoryInfo(AppContext.BaseDirectory); cur != null; cur = cur.Parent)
        {
            if (File.Exists(Path.Combine(cur.FullName, "Dart.sln")))
            {
                var bin = Path.Combine(cur.FullName, "bin");
                if (Directory.Exists(bin)) return bin;
            }
        }
        throw new DirectoryNotFoundException("Could not locate repository bin directory containing fletch\\fletch.exe.");
    }

    private static async Task<(string Method, string Path, string Body)?> ReadHttpRequestAsync(
        NetworkStream ns, CancellationToken ct)
    {
        var buf = new byte[16384];
        var total = 0;
        var headerEnd = -1;
        while (total < buf.Length)
        {
            var n = await ns.ReadAsync(buf.AsMemory(total), ct);
            if (n <= 0) break;
            total += n;
            var cur = Encoding.UTF8.GetString(buf, 0, total);
            headerEnd = cur.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return null;
        var rawReq = Encoding.UTF8.GetString(buf, 0, total);
        var headerPart = rawReq[..headerEnd];
        var reqLines = headerPart.Split("\r\n");
        var parts = reqLines[0].Split(' ');
        if (parts.Length < 2) return null;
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
            var n = await ns.ReadAsync(buf.AsMemory(total), ct);
            if (n <= 0) break;
            total += n;
        }
        var body = contentLen > 0 && total >= bodyStartByte + contentLen
            ? Encoding.UTF8.GetString(buf, bodyStartByte, contentLen)
            : "";
        return (parts[0], parts[1], body);
    }

    private static async Task WriteHttpResponseAndDrainAsync(
        TcpClient client, NetworkStream ns, string statusLine, string respBody, CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(respBody);
        var resp = $"HTTP/1.1 {statusLine}\r\nContent-Type: application/json\r\n" +
                   $"Content-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
        await ns.WriteAsync(Encoding.ASCII.GetBytes(resp), ct);
        if (bodyBytes.Length > 0) await ns.WriteAsync(bodyBytes, ct);
        await ns.FlushAsync(ct);
        try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
        try
        {
            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            drainCts.CancelAfter(1000);
            var drain = new byte[256];
            while (await ns.ReadAsync(drain, drainCts.Token) > 0) { }
        }
        catch { }
    }

    [Fact]
    public void SmartSelectionEngine_MapMemberQuality_MonotonyTiersAndFormatting_ZhAndEn()
    {
        // 1. Score monotony with increasing RTT and strict score-to-tier consistency
        double[] rtts = [20, 40, 80, 120, 180, 260, 380, 520, 800, 1200];
        var prevScore = 101;
        HashSet<string> seenTiers = new(StringComparer.Ordinal);
        foreach (var rtt in rtts)
        {
            var q = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
            {
                Tag = $"N-{rtt}",
                Alive = true,
                EwmaRttMs = rtt,
                Samples = 10,
                JitterMs = 5,
                FailureRate = 0,
                ThroughputKbps = 0
            });
            Assert.NotNull(q.Score);
            var sc = q.Score!.Value;
            Assert.InRange(sc, 5, 100);
            Assert.True(sc <= prevScore, $"Score should be monotonically non-increasing as RTT grows ({rtt}ms: {sc} > {prevScore}).");
            prevScore = sc;

            var expectedTier = sc >= 85 ? "excellent" : sc >= 70 ? "good" : sc >= 50 ? "fair" : "poor";
            Assert.Equal(expectedTier, q.Level);
            Assert.Equal((int)Math.Round(rtt), q.DisplayDelay);
            seenTiers.Add(q.Level);
        }
        Assert.Equal(["excellent", "fair", "good", "poor"], seenTiers.OrderBy(static x => x, StringComparer.Ordinal).ToArray());

        // 2. Monotony across failure rate, jitter, and throughput bonus
        double[] failRates = [0.0, 0.1, 0.3, 0.6, 1.0];
        prevScore = 101;
        foreach (var fr in failRates)
        {
            var q = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
            {
                Tag = "FR", Alive = true, EwmaRttMs = 60, Samples = 10, FailureRate = fr
            });
            Assert.True(q.Score!.Value <= prevScore);
            prevScore = q.Score.Value;
        }

        double[] jitters = [0, 15, 40, 90, 200];
        prevScore = 101;
        foreach (var j in jitters)
        {
            var q = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
            {
                Tag = "JT", Alive = true, EwmaRttMs = 60, Samples = 10, JitterMs = j
            });
            Assert.True(q.Score!.Value <= prevScore);
            prevScore = q.Score.Value;
        }

        double[] throughputs = [0, 5_000, 50_000, 500_000];
        var minTpScore = 0;
        foreach (var tp in throughputs)
        {
            var q = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
            {
                Tag = "TP", Alive = true, EwmaRttMs = 100, Samples = 10, ThroughputKbps = tp
            });
            Assert.True(q.Score!.Value >= minTpScore);
            minTpScore = q.Score.Value;
        }

        // 3. Offline, unprobed, UrlTestLatencyMs fallback, ConsecutiveFails >= 2 cap, and NaN safety
        var offline = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
        {
            Tag = "OFF", Alive = false, EwmaRttMs = 25, Samples = 12, ConsecutiveFails = 3
        });
        Assert.Equal("offline", offline.Level);
        Assert.Equal(0, offline.Score);
        Assert.False(offline.Alive);

        var unprobed = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
        {
            Tag = "NEW", Alive = true, Samples = 0, UrlTestLatencyMs = 0
        });
        Assert.Equal("unknown", unprobed.Level);
        Assert.Null(unprobed.Score);
        Assert.Null(unprobed.DisplayDelay);

        var urlTestOnly = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
        {
            Tag = "UT", Alive = true, Samples = 0, UrlTestLatencyMs = 85
        });
        Assert.Equal(85, urlTestOnly.DisplayDelay);
        Assert.NotNull(urlTestOnly.Score);
        Assert.Equal("excellent", urlTestOnly.Level);

        var capped = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
        {
            Tag = "FLAKY", Alive = true, EwmaRttMs = 20, Samples = 15, ThroughputKbps = 100_000, ConsecutiveFails = 2
        });
        Assert.NotNull(capped.Score);
        Assert.True(capped.Score!.Value <= 44, $"Expected ConsecutiveFails>=2 cap <= 44, got {capped.Score}.");
        Assert.Equal("poor", capped.Level);

        var nonFinite = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
        {
            Tag = "NAN", Alive = true, Samples = 5, EwmaRttMs = double.NaN, UrlTestLatencyMs = 110,
            FailureRate = double.NaN, JitterMs = double.PositiveInfinity, ThroughputKbps = double.NaN, Cost = double.NaN
        });
        Assert.NotNull(nonFinite.Score);
        Assert.InRange(nonFinite.Score!.Value, 5, 100);
        Assert.Equal(0.0, nonFinite.FailureRate);
        Assert.Equal(0.0, nonFinite.JitterMs);
        Assert.Equal(0.0, nonFinite.ThroughputKbps);
        Assert.Equal(0.0, nonFinite.Cost);

        // 4. FormatQualityBadgeText (zh & en)
        Assert.Equal("", SmartSelectionEngine.FormatQualityBadgeText(null, isEn: false));
        Assert.Equal("", SmartSelectionEngine.FormatQualityBadgeText(unprobed, isEn: true));
        Assert.Equal("离线", SmartSelectionEngine.FormatQualityBadgeText(offline, isEn: false));
        Assert.Equal("Offline", SmartSelectionEngine.FormatQualityBadgeText(offline, isEn: true));
        Assert.Equal("95分 · 极佳", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "excellent", Score = 95, Alive = true }, isEn: false));
        Assert.Equal("95 · Excellent", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "excellent", Score = 95, Alive = true }, isEn: true));
        Assert.Equal("78分 · 良好", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "good", Score = 78, Alive = true }, isEn: false));
        Assert.Equal("78 · Good", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "good", Score = 78, Alive = true }, isEn: true));
        Assert.Equal("60分 · 一般", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "fair", Score = 60, Alive = true }, isEn: false));
        Assert.Equal("60 · Fair", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "fair", Score = 60, Alive = true }, isEn: true));
        Assert.Equal("32分 · 较差", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "poor", Score = 32, Alive = true }, isEn: false));
        Assert.Equal("32 · Poor", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "poor", Score = 32, Alive = true }, isEn: true));
        Assert.Equal("良好", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "good", Score = null, Alive = true }, isEn: false));
        Assert.Equal("Good", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "good", Score = null, Alive = true }, isEn: true));

        // 5. FormatQualityTooltip (zh & en)
        Assert.Null(SmartSelectionEngine.FormatQualityTooltip(null, isEn: false));
        Assert.Null(SmartSelectionEngine.FormatQualityTooltip(unprobed, isEn: true));

        var offTipZh = SmartSelectionEngine.FormatQualityTooltip(offline, isEn: false)!;
        var offTipEn = SmartSelectionEngine.FormatQualityTooltip(offline, isEn: true)!;
        Assert.Contains("节点当前不可达", offTipZh);
        Assert.Contains("连续失败 3 次", offTipZh);
        Assert.Contains("Node unreachable", offTipEn);
        Assert.Contains("3 consecutive failures", offTipEn);

        var richQuality = new SmartNodeQuality
        {
            Level = "excellent",
            Score = 92,
            Alive = true,
            Ewma = 42.4,
            JitterMs = 6.2,
            ThroughputKbps = 88_500,
            Samples = 10,
            FailureRate = 0.1
        };
        var richZh = SmartSelectionEngine.FormatQualityTooltip(richQuality, isEn: false)!;
        var richEn = SmartSelectionEngine.FormatQualityTooltip(richQuality, isEn: true)!;
        Assert.Contains("综合评分 92/100（极佳）", richZh);
        Assert.Contains("平滑延迟 42 ms", richZh);
        Assert.Contains("抖动 6 ms", richZh);
        Assert.Contains("测得带宽 88.5 Mbps", richZh);
        Assert.Contains("成功率 90%（10 次采样）", richZh);

        Assert.Contains("Smart Score 92/100 (Excellent)", richEn);
        Assert.Contains("Smooth RTT 42 ms", richEn);
        Assert.Contains("Jitter 6 ms", richEn);
        Assert.Contains("Bandwidth 88.5 Mbps", richEn);
        Assert.Contains("Success 90% (10 samples)", richEn);
    }

    [Fact]
    public void SmartSelectionEngine_NewestFirstDecisions_AdminUnpinFilterAndSummaries_ZhAndEn()
    {
        // Fletch 0.22.1 emits newest-first (Sequence descending) decisions
        List<SmartDecisionEntry> newestFirst =
        [
            new() { Sequence = 5, Bucket = "github.com", RawHost = "github.com", Selected = "🇭🇰 HK-01", Reason = "hedged_win" },
            new() { Sequence = 3, Bucket = "google.com", RawHost = "google.com", Selected = "🇯🇵 JP-01", Reason = "periodic" },
            new() { Sequence = 1, Bucket = "example.com", RawHost = "example.com", Selected = "🇺🇸 US-01", Reason = "initial" },
        ];
        Assert.Equal(5, SmartSelectionEngine.GetLatestDecision(newestFirst)!.Sequence);
        Assert.Equal(5, SmartSelectionEngine.GetLatestRouteDecision(newestFirst)!.Sequence);

        // Administrative * / manual_unpin at higher sequence must NOT mask real route decision
        List<SmartDecisionEntry> withAdminUnpin =
        [
            new() { Sequence = 6, Bucket = "*", RawHost = "*", Selected = "", Reason = "manual_unpin" },
            new() { Sequence = 5, Bucket = "github.com", RawHost = "github.com", Selected = "🇭🇰 HK-01", Reason = "hedged_win" },
            new() { Sequence = 1, Bucket = "old.example", RawHost = "old.example", Selected = "🇺🇸 US-01", Reason = "initial" },
        ];
        Assert.Equal(6, SmartSelectionEngine.GetLatestDecision(withAdminUnpin)!.Sequence);
        var route = SmartSelectionEngine.GetLatestRouteDecision(withAdminUnpin);
        Assert.NotNull(route);
        Assert.Equal(5, route!.Sequence);
        Assert.Equal("🇭🇰 HK-01", route.Selected);

        // Even if Selected is populated (e.g. "*"), wildcard manual_unpin is filtered out
        List<SmartDecisionEntry> onlyAdminUnpin =
        [
            new() { Sequence = 7, Bucket = "*", RawHost = "*", Selected = "*", Reason = "manual_unpin" },
            new() { Sequence = 6, Bucket = "*", RawHost = "*", Selected = "", Reason = "manual-unpin" },
        ];
        Assert.Equal(7, SmartSelectionEngine.GetLatestDecision(onlyAdminUnpin)!.Sequence);
        Assert.Null(SmartSelectionEngine.GetLatestRouteDecision(onlyAdminUnpin));

        // Null inspect formatting (classic Smart introduction restored)
        Assert.Equal("启发式流量学习引擎，毫秒级无感调度", SmartSelectionEngine.FormatStrategyCardSubtitle(null, isEn: false));
        Assert.Equal("Heuristic traffic-learning engine with seamless dispatch", SmartSelectionEngine.FormatStrategyCardSubtitle(null, isEn: true));
        Assert.Equal("", SmartSelectionEngine.FormatDashboardSmartSummary(null, isEn: false));
        Assert.Equal("", SmartSelectionEngine.FormatDashboardSmartSummary(null, isEn: true));

        // Pinned state (flag prefix stripped in dashboard summary; card keeps classic intro)
        var pinnedInspect = new SmartInspectResponse
        {
            Group = AppConstants.SmartGroup,
            Mode = "balanced",
            Preferred = "🇯🇵 JP-01",
            Decisions = withAdminUnpin
        };
        Assert.Equal("启发式流量学习引擎，毫秒级无感调度", SmartSelectionEngine.FormatStrategyCardSubtitle(pinnedInspect, isEn: false));
        Assert.Equal("Heuristic traffic-learning engine with seamless dispatch", SmartSelectionEngine.FormatStrategyCardSubtitle(pinnedInspect, isEn: true));
        Assert.Equal("智能选路：已手动固定 → JP-01", SmartSelectionEngine.FormatDashboardSmartSummary(pinnedInspect, isEn: false));
        Assert.Equal("Smart Routing: Pinned → JP-01", SmartSelectionEngine.FormatDashboardSmartSummary(pinnedInspect, isEn: true));

        // Active route state with newest-first decisions + leading admin unpin
        var activeInspect = new SmartInspectResponse
        {
            Group = AppConstants.SmartGroup,
            Mode = "latency",
            Preferred = "",
            Members = [new() { Tag = "🇭🇰 HK-01" }, new() { Tag = "🇯🇵 JP-01" }],
            Buckets =
            [
                new() { Bucket = "github.com", Selected = "🇭🇰 HK-01" },
                new() { Bucket = "google.com", Selected = "🇯🇵 JP-01" },
                new() { Bucket = "openai.com", Selected = "🇯🇵 JP-01" }
            ],
            Decisions = withAdminUnpin
        };
        Assert.Equal("启发式流量学习引擎，毫秒级无感调度",
            SmartSelectionEngine.FormatStrategyCardSubtitle(activeInspect, isEn: false));
        Assert.Equal("Heuristic traffic-learning engine with seamless dispatch",
            SmartSelectionEngine.FormatStrategyCardSubtitle(activeInspect, isEn: true));

        var activeSumZh = SmartSelectionEngine.FormatDashboardSmartSummary(activeInspect, isEn: false);
        var activeSumEn = SmartSelectionEngine.FormatDashboardSmartSummary(activeInspect, isEn: true);
        Assert.Equal("智能选路（低延迟优先）· 已分流 3 个站点 · 最近：github.com → HK-01（并发竞速胜出）", activeSumZh);
        Assert.Equal("Smart Routing (Low Latency) · 3 sites · Latest: github.com → HK-01 (Parallel race winner)", activeSumEn);
        Assert.DoesNotContain("* →", activeSumZh);
        Assert.DoesNotContain("manual_unpin", activeSumZh);
        Assert.DoesNotContain("* →", activeSumEn);
        Assert.DoesNotContain("manual_unpin", activeSumEn);

        // Idle state with ONLY admin unpin events (must never render "* → (manual_unpin)")
        var idleInspect = new SmartInspectResponse
        {
            Group = AppConstants.SmartGroup,
            Mode = "stable",
            Preferred = "",
            Members = [new() { Tag = "N1" }, new() { Tag = "N2" }, new() { Tag = "N3" }, new() { Tag = "N4" }],
            Buckets = [],
            Decisions = onlyAdminUnpin
        };
        Assert.Equal("启发式流量学习引擎，毫秒级无感调度",
            SmartSelectionEngine.FormatStrategyCardSubtitle(idleInspect, isEn: false));
        Assert.Equal("Heuristic traffic-learning engine with seamless dispatch",
            SmartSelectionEngine.FormatStrategyCardSubtitle(idleInspect, isEn: true));

        var idleSumZh = SmartSelectionEngine.FormatDashboardSmartSummary(idleInspect, isEn: false);
        var idleSumEn = SmartSelectionEngine.FormatDashboardSmartSummary(idleInspect, isEn: true);
        Assert.Equal("智能选路（稳定性优先）· 监控 4 个节点，按站点自动择优", idleSumZh);
        Assert.Equal("Smart Routing (Stability First) · Monitoring 4 nodes", idleSumEn);
        Assert.DoesNotContain("* →", idleSumZh);
        Assert.DoesNotContain("manual_unpin", idleSumZh);
        Assert.DoesNotContain("* →", idleSumEn);
        Assert.DoesNotContain("manual_unpin", idleSumEn);
    }

    [Fact]
    public void SmartSelectionEngine_ReasonModeTranslations_AndI18nCompleteness()
    {
        (string? Token, string ExpectedZh, string ExpectedEn)[] reasonCases =
        [
            (null, "智能调度", "Auto-routed"),
            ("", "智能调度", "Auto-routed"),
            ("initial", "初始选路", "Initial route"),
            ("cold_start", "初始选路", "Initial route"),
            ("periodic", "自动择优", "Auto-optimized"),
            ("better_cost", "自动择优", "Auto-optimized"),
            ("hedged_win", "并发竞速胜出", "Parallel race winner"),
            ("fast_fallback", "并发竞速胜出", "Parallel race winner"),
            ("soft_fail_latency", "高延迟自动切换", "High-latency switch"),
            ("hard_fail", "故障自动切换", "Failover on error"),
            ("relay_retry", "重试自动切换", "Retry failover"),
            ("ecmp-reroll", "负载均衡分流", "Load balanced"),
            ("ecmp_reroll", "负载均衡分流", "Load balanced"),
            ("manual_pin", "手动固定", "Manually pinned"),
            ("manual_unpin", "已恢复自动选路", "Auto-routing resumed"),
            ("probe-recovered", "节点恢复回切", "Node recovered"),
            ("probe_recovered", "节点恢复回切", "Node recovered"),
            ("ttl_expired", "路由刷新", "Route refreshed"),
            ("experimental_future_reason", "智能调度", "experimental future reason"),
        ];

        foreach (var (token, expectedZh, expectedEn) in reasonCases)
        {
            var zh = SmartSelectionEngine.FormatDecisionReason(token, isEn: false);
            var en = SmartSelectionEngine.FormatDecisionReason(token, isEn: true);
            Assert.Equal(expectedZh, zh);
            Assert.Equal(expectedEn, en);
            Assert.DoesNotContain('_', zh);
            Assert.DoesNotContain('_', en);
        }

        Assert.Equal("低延迟优先", SmartSelectionEngine.FormatModeLabel("latency", isEn: false));
        Assert.Equal("Low Latency", SmartSelectionEngine.FormatModeLabel("latency", isEn: true));
        Assert.Equal("稳定性优先", SmartSelectionEngine.FormatModeLabel("stable", isEn: false));
        Assert.Equal("Stability First", SmartSelectionEngine.FormatModeLabel("stable", isEn: true));
        Assert.Equal("均衡选路", SmartSelectionEngine.FormatModeLabel("balanced", isEn: false));
        Assert.Equal("Balanced", SmartSelectionEngine.FormatModeLabel("balanced", isEn: true));
        Assert.Equal("均衡选路", SmartSelectionEngine.FormatModeLabel(null, isEn: false));
        Assert.Equal("Balanced", SmartSelectionEngine.FormatModeLabel("unknown", isEn: true));

        (string Key, string ExpectedZh, string ExpectedEn)[] requiredI18n =
        [
            ("quality.excellent", "极佳", "Excellent"),
            ("quality.good", "稳定", "Stable"),
            ("quality.fair", "一般", "Fair"),
            ("quality.poor", "较差", "Poor"),
            ("quality.offline", "离线", "Offline"),
            ("tools.mainConfig", "主配置编辑器", "Main Config Editor"),
        ];
        foreach (var (key, expectedZh, expectedEn) in requiredI18n)
        {
            var zh = I18n.T(key, "zh");
            var en = I18n.T(key, "en");
            Assert.NotEqual(key, zh);
            Assert.NotEqual(key, en);
            Assert.Equal(expectedZh, zh);
            Assert.Equal(expectedEn, en);
        }
    }

    [Fact]
    public void HaloLatencyBucketStats_DartJsonContext_DeserializesSamplesAndLegacyCount()
    {
        const string payload = """
            {
              "quicDial": {
                "samples": 42,
                "avgMs": 12.1,
                "maxMs": 28.5,
                "p50Ms": 11.4,
                "p95Ms": 21.0,
                "p99Ms": 25.0,
                "p999Ms": 28.5
              },
              "h2Dial": {
                "count": 17,
                "p50Ms": 18.0,
                "p95Ms": 30.0,
                "p99Ms": 45.0
              },
              "tcpSpliceDial": {
                "samples": 9,
                "count": 3,
                "p50Ms": 5.2
              },
              "serverAuth": {},
              "quicZeroRttAccepted": 11
            }
            """;

        var perf = JsonSerializer.Deserialize(payload, DartJsonContext.Default.HaloPerformanceResponse);
        Assert.NotNull(perf);
        Assert.Equal(11, perf!.QuicZeroRttAccepted);

        Assert.NotNull(perf.QuicDial);
        Assert.Equal(42, perf.QuicDial!.Samples);
        Assert.Equal(0, perf.QuicDial.Count);
        Assert.Equal(42, perf.QuicDial.EffectiveCount);
        Assert.Equal(12.1, perf.QuicDial.AvgMs, 3);
        Assert.Equal(28.5, perf.QuicDial.MaxMs, 3);
        Assert.Equal(11.4, perf.QuicDial.P50Ms, 3);
        Assert.Equal(21.0, perf.QuicDial.P95Ms, 3);
        Assert.Equal(25.0, perf.QuicDial.P99Ms, 3);
        Assert.Equal(28.5, perf.QuicDial.P999Ms, 3);

        Assert.NotNull(perf.H2Dial);
        Assert.Equal(0, perf.H2Dial!.Samples);
        Assert.Equal(17, perf.H2Dial.Count);
        Assert.Equal(17, perf.H2Dial.EffectiveCount);

        Assert.NotNull(perf.TcpSpliceDial);
        Assert.Equal(9, perf.TcpSpliceDial!.EffectiveCount);

        Assert.NotNull(perf.ServerAuth);
        Assert.Equal(0, perf.ServerAuth!.EffectiveCount);
    }

    [Fact]
    public async Task DartController_SmartV2StartupHotReloadUnpinGuard_AndTelemetryFallbacks()
    {
        var requests = new List<(string Method, string Path, string Body)>();
        var mockPreferred = "";

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(15_000);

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
                    var req = await ReadHttpRequestAsync(ns, serverCts.Token);
                    if (req == null) continue;
                    var (method, path, body) = req.Value;
                    lock (requests) requests.Add((method, path, body));

                    string statusLine;
                    string respBody;
                    if (method == "GET" && path.Contains("/smart?limit=", StringComparison.Ordinal))
                    {
                        var pref = Volatile.Read(ref mockPreferred);
                        statusLine = "200 OK";
                        respBody =
                            $$"""{"group":"🧠 Smart","mode":"balanced","preferred":"{{pref}}","egressGeneration":2,""" +
                            """ "members":[{"tag":"HK-01","alive":true,"ewmaRttMs":44.6,"samples":8}],"buckets":[],"decisions":[]}""";
                    }
                    else if (method == "DELETE" && path.EndsWith("/smart/pin", StringComparison.Ordinal))
                    {
                        Volatile.Write(ref mockPreferred, "");
                        statusLine = "204 No Content";
                        respBody = "";
                    }
                    else if (method == "PUT" && path.StartsWith("/proxies/", StringComparison.Ordinal))
                    {
                        statusLine = "204 No Content";
                        respBody = "";
                    }
                    else
                    {
                        statusLine = "404 Not Found";
                        respBody = "{}";
                    }
                    await WriteHttpResponseAndDrainAsync(client, ns, statusLine, respBody, serverCts.Token);
                }
            }
        });

        try
        {
            var dir = Path.Combine(_tempDir, "ctrl-smart-unpin");
            var noBin = Path.Combine(_tempDir, "no-bin-smart");
            Directory.CreateDirectory(noBin);

            using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new NoOpSystemProxyBackend());
            ctrl.Store.UpdateSettings(s =>
            {
                s.ClashApiPort = port;
                s.AutoSetSystemProxy = false;
            });
            List<ProxyNode> nodes =
            [
                new() { Name = "HK-01", Type = "socks5", Server = "127.0.0.1", Port = 1081 },
                new() { Name = "JP-01", Type = "socks5", Server = "127.0.0.1", Port = 1082 },
                new() { Name = "SG-01", Type = "socks5", Server = "127.0.0.1", Port = 1083 },
            ];
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-smart",
                Name = "SmartSub",
                Format = "clash",
                Nodes = nodes
            }, makeActiveIfNone: true);
            ctrl.Store.SelectedNode = AppConstants.SmartGroup;
            ctrl.Store.SetNodeOverride(null);
            ctrl.SetBackgroundDeepSleep(true);
            ctrl.Runtime.StartCoreTestHook = (_, _) =>
            {
                ctrl.Runtime.ForceCoreRunningForTest = true;
                return Task.CompletedTask;
            };
            ctrl.Runtime.StopCoreTestHook = () =>
            {
                ctrl.Runtime.ForceCoreRunningForTest = false;
                return Task.CompletedTask;
            };
            ctrl.HotReloadTestHook = (_, _, _, _) => Task.FromResult(true);

            // 1. Startup with pin == null and Preferred == "": DELETE .../smart/pin MUST NOT be called
            Volatile.Write(ref mockPreferred, "");
            await ctrl.StartCoreAsync();
            lock (requests)
            {
                Assert.Contains(requests, r => r.Method == "GET" && r.Path.Contains("/smart?limit=", StringComparison.Ordinal));
                Assert.DoesNotContain(requests, r => r.Method == "DELETE" && r.Path.EndsWith("/smart/pin", StringComparison.Ordinal));
                Assert.DoesNotContain(requests, r => r.Method == "PUT" && r.Body.Contains("\"name\":\"\"", StringComparison.Ordinal));
                requests.Clear();
            }

            // 2. Hot-reload with pin == null and Preferred == "": DELETE .../smart/pin MUST NOT be called
            await ctrl.RestartCoreIfRunningAsync();
            lock (requests)
            {
                Assert.Contains(requests, r => r.Method == "GET" && r.Path.Contains("/smart?limit=", StringComparison.Ordinal));
                Assert.DoesNotContain(requests, r => r.Method == "DELETE" && r.Path.EndsWith("/smart/pin", StringComparison.Ordinal));
                requests.Clear();
            }

            // 3. Hot-reload with pin == null and stale kernel Preferred == "HK-01": DELETE .../smart/pin MUST be called
            Volatile.Write(ref mockPreferred, "HK-01");
            await ctrl.RestartCoreIfRunningAsync();
            lock (requests)
            {
                Assert.Equal(1, requests.Count(r => r.Method == "DELETE" && r.Path.EndsWith("/smart/pin", StringComparison.Ordinal)));
                requests.Clear();
            }
            Assert.Equal("", ctrl.Smart.LatestInspect?.Preferred);

            // 4. Startup with pin == null and stale kernel Preferred == "HK-01": DELETE .../smart/pin MUST be called
            await ctrl.StopCoreAsync(rememberStopped: false);
            Volatile.Write(ref mockPreferred, "HK-01");
            await ctrl.StartCoreAsync();
            lock (requests)
            {
                Assert.Equal(1, requests.Count(r => r.Method == "DELETE" && r.Path.EndsWith("/smart/pin", StringComparison.Ordinal)));
                requests.Clear();
            }
            Assert.Equal("", ctrl.Smart.LatestInspect?.Preferred);

            // 5. GetEffectiveNodeDelay & GetAvailableNodesSummary fallback to Smart v2 telemetry
            ctrl.Api.ClearDelayCaches();
            ctrl.Smart.Reset();
            Assert.Null(ctrl.GetEffectiveNodeDelay("HK-01"));
            Assert.Equal((0, 3, false), ctrl.GetAvailableNodesSummary(nodes, running: true));

            ctrl.Smart.UpdateFromKernelInspect(new SmartInspectResponse
            {
                Group = AppConstants.SmartGroup,
                Mode = "balanced",
                Members =
                [
                    new() { Tag = "HK-01", Alive = true, EwmaRttMs = 44.6, Samples = 8 },
                    new() { Tag = "JP-01", Alive = true, Samples = 0, UrlTestLatencyMs = 82 },
                    new() { Tag = "SG-01", Alive = false, ConsecutiveFails = 3 }
                ]
            });

            Assert.False(ctrl.Api.TryGetSessionDelay("HK-01", out _));
            Assert.False(ctrl.Api.TryGetSessionDelay("JP-01", out _));
            Assert.False(ctrl.Api.TryGetSessionDelay("SG-01", out _));

            Assert.Equal(45, ctrl.GetEffectiveNodeDelay("HK-01"));
            Assert.Equal(82, ctrl.GetEffectiveNodeDelay("JP-01"));
            Assert.Null(ctrl.GetEffectiveNodeDelay("SG-01"));
            Assert.Null(ctrl.GetEffectiveNodeDelay(null));

            Assert.Equal((2, 3, true), ctrl.GetAvailableNodesSummary(nodes, running: true));
            Assert.Equal((0, 3, false), ctrl.GetAvailableNodesSummary(nodes, running: false));

            ctrl.Api.RecordSessionDelayForTest("SG-01", 120);
            Assert.Equal((3, 3, true), ctrl.GetAvailableNodesSummary(nodes, running: true));
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public void MainConfig_TemplateAndEditorText_RoundTripAndGuiSettingSync()
    {
        var zhTpl = CoreConfigBuilder.BuildMainConfigTemplate(new AppSettings { Language = "zh" });
        var enTpl = CoreConfigBuilder.BuildMainConfigTemplate(new AppSettings { Language = "en" });
        Assert.Contains("mixed-port: 7890", zhTpl);
        Assert.Contains("mixed-port: 7890", enTpl);

        var defaultSettings = new AppSettings { Language = "en" };
        Assert.Equal(enTpl, CoreConfigBuilder.BuildMainConfigEditorText(defaultSettings));

        const string customYaml = """
            # Custom top comment preserved
            mixed-port: 7890 # inline port comment
            allow-lan: true
            socks-port: 7891
            mode: rule
            log-level: info
            ipv6: false

            # Custom hosts section preserved
            hosts:
              custom.local: 10.0.0.9

            tun:
              enable: false
              device: Dart TUN
              stack: smoltcp
              mtu: 1500
              auto-route: true
              strict-route: true
              auto-detect-interface: true
              dns-hijack:
                - 'any:53'

            prepend-rules:
              - DOMAIN-SUFFIX,preserved.example,DIRECT
            """;

        var settings = new AppSettings { Language = "en" };
        CoreConfigBuilder.ValidateAndApplyMainConfigToSettings(customYaml, settings, isEn: true);
        Assert.Equal(7890, settings.MixedPort);
        Assert.Equal("rule", settings.ClashMode);
        Assert.Equal("info", settings.LogLevel);
        Assert.False(settings.EnableIpv6);
        Assert.False(settings.EnableTun);
        Assert.Equal(1500, settings.TunMtu);
        Assert.Equal("smoltcp", settings.TunStack);

        // Mutate GUI settings and verify BuildMainConfigEditorText syncs scalars in-place while preserving comments & custom sections
        settings.MixedPort = 17890;
        settings.ClashMode = "global";
        settings.LogLevel = "warn";
        settings.EnableIpv6 = true;
        settings.EnableTun = true;
        settings.TunMtu = 1400;
        settings.TunStack = "system";

        var synced = CoreConfigBuilder.BuildMainConfigEditorText(settings);
        Assert.Contains("# Custom top comment preserved", synced);
        Assert.Contains("mixed-port: 17890 # inline port comment", synced);
        Assert.Contains("allow-lan: true", synced);
        Assert.Contains("socks-port: 7891", synced);
        Assert.Contains("mode: global", synced);
        Assert.Contains("log-level: warning", synced);
        Assert.Contains("ipv6: true", synced);
        Assert.Contains("# Custom hosts section preserved", synced);
        Assert.Contains("custom.local: 10.0.0.9", synced);
        Assert.Contains("  enable: true", synced);
        Assert.Contains("  stack: system", synced);
        Assert.Contains("  mtu: 1400", synced);
        Assert.Contains("DOMAIN-SUFFIX,preserved.example,DIRECT", synced);

        var roundTripped = new AppSettings { Language = "en" };
        CoreConfigBuilder.ValidateAndApplyMainConfigToSettings(synced, roundTripped, isEn: true);
        Assert.Equal(17890, roundTripped.MixedPort);
        Assert.Equal("global", roundTripped.ClashMode);
        Assert.Equal("warn", roundTripped.LogLevel);
        Assert.True(roundTripped.EnableIpv6);
        Assert.True(roundTripped.EnableTun);
        Assert.Equal(1400, roundTripped.TunMtu);
        Assert.Equal("system", roundTripped.TunStack);
    }

    [Fact]
    public async Task MainConfig_BuildOverlayMerge_SafetyValidationAndLiveFletchCheck()
    {
        const string overlayYaml = """
            mixed-port: 7890
            allow-lan: true
            socks-port: 7891
            mode: rule
            log-level: info
            ipv6: false
            external-controller: 127.0.0.1:19999
            secret: user-supplied-secret-must-be-ignored
            sniffer:
              enable: true
              force-dns-mapping: true
              parse-pure-ip: true
              override-destination: false
              sniff:
                TLS:
                  ports:
                    - 443
            hosts:
              app.internal: 10.20.30.40
              override.internal: 10.99.0.1
            dns:
              enable: true
              ipv6: false
              enhanced-mode: fake-ip
              fake-ip-range: 198.18.0.1/16
              nameserver:
                - 223.5.5.5
              fallback:
                - 1.1.1.1
            prepend-rules:
              - DOMAIN-SUFFIX,prepend-smart.example,Smart
              - DOMAIN-SUFFIX,prepend-proxy.example,PROXY
            append-rules:
              - DOMAIN-SUFFIX,append-direct.example,DIRECT
            """;

        var settings = new AppSettings
        {
            MixedPort = 7890,
            ClashApiPort = 9090,
            UseProfileDns = true,
            UseBuiltinRules = false,
            Language = "en"
        };
        CoreConfigBuilder.ValidateAndApplyMainConfigToSettings(overlayYaml, settings, isEn: true);

        var profile = new HydratedSubscription
        {
            Id = "sub-overlay",
            Name = "OverlaySub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK-01", Type = "socks5", Server = "127.0.0.1", Port = 1080 }],
            ClashHosts = new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                ["profile-only.internal"] = ["10.1.1.1"],
                ["override.internal"] = ["10.1.1.2"]
            },
            ClashRules =
            [
                "DOMAIN-SUFFIX,profile-mid.example,PROXY",
                "MATCH,PROXY"
            ]
        };

        const string managedSecret = "dart-managed-secret-0123456789ab";
        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = settings,
            ClashApiSecret = managedSecret,
            HasGeoData = true,
            KernelSmart = true,
            KernelSmartMode = true
        });

        Assert.Contains("allow-lan: true", built.Yaml);
        Assert.Contains("socks-port: 7891", built.Yaml);
        Assert.Contains("external-controller: '127.0.0.1:9090'", built.Yaml);
        Assert.DoesNotContain("127.0.0.1:19999", built.Yaml);
        Assert.Contains($"secret: {managedSecret}", built.Yaml);
        Assert.DoesNotContain("user-supplied-secret-must-be-ignored", built.Yaml);
        Assert.Contains("override-destination: false", built.Yaml);
        Assert.Contains("app.internal: '10.20.30.40'", built.Yaml);
        Assert.Contains("override.internal: '10.99.0.1'", built.Yaml);
        Assert.Contains("profile-only.internal: '10.1.1.1'", built.Yaml);
        Assert.DoesNotContain("10.1.1.2", built.Yaml);
        Assert.Contains("223.5.5.5", built.Yaml);
        Assert.Contains("1.1.1.1", built.Yaml);

        var idxPrepSmart = built.Rules.ToList().IndexOf($"DOMAIN-SUFFIX,prepend-smart.example,{AppConstants.SmartGroup}");
        var idxPrepProxy = built.Rules.ToList().IndexOf($"DOMAIN-SUFFIX,prepend-proxy.example,{AppConstants.ProxyGroup}");
        var idxProfileMid = built.Rules.ToList().IndexOf($"DOMAIN-SUFFIX,profile-mid.example,{AppConstants.ProxyGroup}");
        var idxAppend = built.Rules.ToList().IndexOf("DOMAIN-SUFFIX,append-direct.example,DIRECT");
        var idxMatch = built.Rules.Count - 1;
        Assert.True(idxPrepSmart >= 0 && idxPrepProxy > idxPrepSmart);
        Assert.True(idxProfileMid > idxPrepProxy);
        Assert.True(idxAppend > idxProfileMid && idxAppend < idxMatch);
        Assert.StartsWith("MATCH,", built.Rules[idxMatch], StringComparison.Ordinal);

        Assert.True(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(built.Yaml, out _, out var svcErr), svcErr);

        var binDir = ResolveRepoBinDirectory();
        var fletchExe = Path.Combine(binDir, "fletch", AppConstants.FletchBinaryName);
        Assert.True(File.Exists(fletchExe), $"Expected bundled fletch binary at {fletchExe}");

        var checkDir = Path.Combine(_tempDir, "fletch-overlay-check");
        var store = new AppStore(checkDir);
        using var core = new CoreManager(store, bundledBinDirectory: binDir);
        var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
        Assert.True(ok, $"fletch.exe --check failed on merged MainConfig YAML: {output}");
    }

    [Fact]
    public async Task MainConfig_RejectsUnsafeAndManagedKeys_WithoutMutatingAppStore()
    {
        var dir = Path.Combine(_tempDir, "main-cfg-reject");
        var noBin = Path.Combine(_tempDir, "no-bin-reject");
        Directory.CreateDirectory(noBin);

        using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new NoOpSystemProxyBackend());
        ctrl.Store.UpdateSettings(s =>
        {
            s.MixedPort = 7895;
            s.MainConfigYaml = null;
        });
        var initialVersion = ctrl.Store.StoreMutationVersion;

        string[] invalidConfigs =
        [
            "mixed-port: 7890\nlisteners:\n  - name: bad\n    type: mixed\n    port: 8888\n",
            "mixed-port: 7890\nexternal-ui: ./ui\n",
            "mixed-port: 7890\nexternal-controller-tls: 127.0.0.1:9443\n",
            "mixed-port: 7890\nhosts:\n  a.local: &a 10.0.0.1\n",
            "mixed-port: 7890\nhosts:\n  a.local: 10.0.0.1\n  b.local: *a\n",
            "mixed-port: 7890\nhosts:\n  <<: {}\n",
            "mixed-port: 7890\nexternal-controller: 0.0.0.0:9090\n",
            "mixed-port: 7890\nproxies:\n  - name: p1\n    type: socks5\n    server: 1.2.3.4\n    port: 1080\n",
        ];

        foreach (var badYaml in invalidConfigs)
        {
            var probeSettings = ctrl.Store.GetSettings();
            Assert.Throws<InvalidDataException>(() =>
                CoreConfigBuilder.ValidateAndApplyMainConfigToSettings(badYaml, probeSettings, isEn: true));
            Assert.Null(probeSettings.MainConfigYaml);
            Assert.Equal(7895, probeSettings.MixedPort);

            await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveMainConfigYamlAsync(badYaml));
            var after = ctrl.Store.GetSettings();
            Assert.Null(after.MainConfigYaml);
            Assert.Equal(7895, after.MixedPort);
            Assert.Equal(initialVersion, ctrl.Store.StoreMutationVersion);
        }
    }

    [Fact]
    public async Task MainConfig_SaveResetLifecycle_AndBackupManifestVerifierRoundTrip()
    {
        var dir = Path.Combine(_tempDir, "main-cfg-lifecycle");
        var binDir = ResolveRepoBinDirectory();

        using var ctrl = new DartController(dir, bundledBinDirectory: binDir, proxyBackend: new NoOpSystemProxyBackend());
        Assert.Null(ctrl.GetEffectiveActiveProfileId());
        Assert.False(ctrl.HasCustomMainConfig);

        // 1. SaveMainConfigYamlAsync with 0 nodes (synthetic fallback profile + live fletch.exe --check)
        const string zeroNodeYaml = """
            mixed-port: 17892
            allow-lan: true
            mode: direct
            log-level: debug
            """;
        await ctrl.SaveMainConfigYamlAsync(zeroNodeYaml);
        Assert.True(ctrl.HasCustomMainConfig);
        var sAfterZero = ctrl.Store.GetSettings();
        Assert.Equal(17892, sAfterZero.MixedPort);
        Assert.Equal("direct", sAfterZero.ClashMode);
        Assert.Equal("debug", sAfterZero.LogLevel);
        Assert.Contains("allow-lan: true", sAfterZero.MainConfigYaml);
        Assert.Contains("mixed-port: 17892", ctrl.GetMainConfigEditorContent());

        // 2. SaveMainConfigYamlAsync with an active profile
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-main-cfg",
            Name = "MainCfgSub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Node-A", Type = "socks5", Server = "127.0.0.1", Port = 1080 }]
        }, makeActiveIfNone: true);

        const string activeProfYaml = """
            mixed-port: 17893
            allow-lan: true
            socks-port: 17894
            mode: global
            log-level: info
            prepend-rules:
              - DOMAIN-SUFFIX,saved-active.example,DIRECT
            """;
        await ctrl.SaveMainConfigYamlAsync(activeProfYaml);
        Assert.True(ctrl.HasCustomMainConfig);
        Assert.Equal(17893, ctrl.Store.GetSettings().MixedPort);
        Assert.Equal("global", ctrl.Store.GetSettings().ClashMode);

        var (_, builtWithCustom) = await ctrl.BuildCurrentConfigInternalAsync();
        Assert.Contains("mixed-port: 17893", builtWithCustom.Yaml);
        Assert.Contains("socks-port: 17894", builtWithCustom.Yaml);
        Assert.Contains("DOMAIN-SUFFIX,saved-active.example,DIRECT", builtWithCustom.Rules);

        // 3. ResetMainConfigYamlAsync restores default template while preserving synced port/mode settings
        await ctrl.ResetMainConfigYamlAsync();
        Assert.False(ctrl.HasCustomMainConfig);
        var sAfterReset = ctrl.Store.GetSettings();
        Assert.Null(sAfterReset.MainConfigYaml);
        Assert.Equal(17893, sAfterReset.MixedPort);
        Assert.Equal("global", sAfterReset.ClashMode);

        var resetEditorText = ctrl.GetMainConfigEditorContent();
        Assert.Contains("mixed-port: 17893", resetEditorText);
        Assert.Contains("mode: global", resetEditorText);
        Assert.DoesNotContain("socks-port: 17894", resetEditorText);
        Assert.DoesNotContain("saved-active.example", resetEditorText);

        // 4. BackupManifestVerifier bm1 hash verification round-trip with and without MainConfigYaml
        var snapNull = ctrl.Store.ExportSnapshot();
        Assert.Null(snapNull.Settings.MainConfigYaml);
        var expectedNull = BackupManifestVerifier.ComputeExpectedForSnapshot(snapNull);
        var fromStoreNull = BackupManifestVerifier.ComputeFromStore(ctrl.Store);
        Assert.True(fromStoreNull.PayloadFilesHealthy, fromStoreNull.FilesFailureDetail);
        Assert.NotNull(fromStoreNull.Manifest);
        Assert.Empty(BackupManifestVerifier.GetMismatchedSections(expectedNull, fromStoreNull.Manifest!, fromStoreNull.PayloadFilesHealthy));
        Assert.True(BackupManifestVerifier.TryParse(expectedNull.ToToken(), out var parsedNull));
        Assert.Equal(expectedNull, parsedNull);

        // Whitespace-only MainConfigYaml must produce identical bm1 hash to null
        var snapBlank = ctrl.Store.ExportSnapshot();
        snapBlank.Settings.MainConfigYaml = "   \n\t  ";
        var expectedBlank = BackupManifestVerifier.ComputeExpectedForSnapshot(snapBlank);
        Assert.Equal(expectedNull.ToToken(), expectedBlank.ToToken());

        // Set MainConfigYaml and verify distinct bm1 hash + full backup/restore round-trip
        await ctrl.SaveMainConfigYamlAsync(activeProfYaml);
        var snapWithMain = ctrl.Store.ExportSnapshot();
        var expectedWithMain = BackupManifestVerifier.ComputeExpectedForSnapshot(snapWithMain);
        var fromStoreWithMain = BackupManifestVerifier.ComputeFromStore(ctrl.Store);
        Assert.True(fromStoreWithMain.PayloadFilesHealthy, fromStoreWithMain.FilesFailureDetail);
        Assert.NotNull(fromStoreWithMain.Manifest);
        Assert.Empty(BackupManifestVerifier.GetMismatchedSections(
            expectedWithMain, fromStoreWithMain.Manifest!, fromStoreWithMain.PayloadFilesHealthy));
        Assert.NotEqual(expectedNull.Settings, expectedWithMain.Settings);
        Assert.NotEqual(expectedNull.ToToken(), expectedWithMain.ToToken());

        var backupPath = Path.Combine(_tempDir, "main-cfg-backup.json");
        ctrl.Backups.ExportBackup(backupPath);

        await ctrl.ResetMainConfigYamlAsync();
        Assert.False(ctrl.HasCustomMainConfig);
        var afterResetManifest = BackupManifestVerifier.ComputeFromStore(ctrl.Store);
        Assert.Equal(expectedNull.ToToken(), afterResetManifest.Manifest!.ToToken());

        var summary = ctrl.Backups.SelectBackupFile(backupPath);
        ctrl.Backups.RestoreSelectedBackup(summary.Token);
        var afterRestoreManifest = BackupManifestVerifier.ComputeFromStore(ctrl.Store);
        Assert.True(afterRestoreManifest.PayloadFilesHealthy, afterRestoreManifest.FilesFailureDetail);
        Assert.Equal(expectedWithMain.ToToken(), afterRestoreManifest.Manifest!.ToToken());
        Assert.Equal(snapWithMain.Settings.MainConfigYaml, ctrl.Store.GetSettings().MainConfigYaml);
    }

    [Fact]
    public void PooledBufferWriter_EliminatesThreadStaticBuffers_ZeroesSecretsOnDispose_AndIsThreadSafe()
    {
        // 1. Reflection audit: zero [ThreadStatic] ArrayBufferWriter/PooledBufferWriter/array buffers remain in Dart.Core
        const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var type in typeof(CoreConfigBuilder).Assembly.GetTypes())
        {
            foreach (var field in type.GetFields(StaticFlags))
            {
                if (field.GetCustomAttribute<ThreadStaticAttribute>() is null) continue;
                var ft = field.FieldType;
                var genericDef = ft.IsGenericType ? ft.GetGenericTypeDefinition() : null;
                Assert.False(
                    genericDef == typeof(ArrayBufferWriter<>) || genericDef == typeof(PooledBufferWriter<>) || ft.IsArray,
                    $"Unexpected [ThreadStatic] buffer field {type.FullName}.{field.Name} ({ft.Name}).");
            }
        }

        // 2. Direct PooledBufferWriter<T> behavior: secret zeroing, multi-step growth, disposal, and oversize fallback
        const string secret = "secret: my-api-secret-token-9876543210";
        char[]? rentedBacking;
        var writer = new PooledBufferWriter<char>(256);
        writer.Write(secret.AsSpan());
        Assert.Equal(secret, new string(writer.WrittenSpan));
        rentedBacking = writer.UnsafeBufferForTest;
        Assert.NotNull(rentedBacking);
        writer.Dispose();
        Assert.Equal(0, writer.Capacity);
        Assert.True(rentedBacking!.AsSpan(0, secret.Length).IndexOfAnyExcept('\0') < 0,
            "Written prefix must be cleared before returning pooled buffer to ArrayPool.");
        Assert.Throws<ObjectDisposedException>(() => _ = writer.WrittenSpan.Length);
        Assert.Throws<ObjectDisposedException>(() => _ = writer.GetSpan(1));
        Assert.Throws<ObjectDisposedException>(() => writer.Advance(0));

        using (var growWriter = new PooledBufferWriter<char>(256))
        {
            var expected = new StringBuilder();
            for (var i = 0; i < 64; i++)
            {
                var chunk = $"line-{i:D3}-abcdefghijklmnopqrstuvwxyz0123456789\n";
                if (i % 2 == 0)
                {
                    growWriter.Write(chunk.AsSpan());
                }
                else
                {
                    var dst = growWriter.GetSpan(chunk.Length);
                    chunk.AsSpan().CopyTo(dst);
                    growWriter.Advance(chunk.Length);
                }
                expected.Append(chunk);
            }
            Assert.Equal(expected.ToString(), new string(growWriter.WrittenSpan));
            Assert.Throws<InvalidOperationException>(() => growWriter.Advance(-1));
            Assert.Throws<InvalidOperationException>(() => growWriter.Advance(growWriter.FreeCapacity + 1));
            growWriter.ResetWrittenCount();
            Assert.Equal(0, growWriter.WrittenCount);
        }

        using (var largeWriter = new PooledBufferWriter<byte>(PooledBufferWriter<byte>.MaxPooledElements + 16))
        {
            largeWriter.Write("oversize-ok"u8);
            Assert.Equal("oversize-ok", Encoding.UTF8.GetString(largeWriter.WrittenSpan));
        }

        // 3. Multi-threaded concurrency across ClashYamlParser, CoreConfigBuilder (incl. MainConfig), and ModelFingerprints
        const string clashYaml = """
            mixed-port: 7890
            hosts:
              corp.internal: 10.10.0.5
            dns:
              enable: true
              nameserver: [223.5.5.5, https://1.1.1.1/dns-query]
            proxies:
              - { name: "HK-VLESS", type: vless, server: hk.example.com, port: 443, uuid: 00000000-0000-0000-0000-000000000001, tls: true, servername: hk.example.com }
              - { name: "JP-Trojan", type: trojan, server: jp.example.com, port: 443, password: pw-secret, sni: jp.example.com }
              - { name: "SG-SS", type: ss, server: sg.example.com, port: 8388, cipher: aes-256-gcm, password: ss-secret }
            proxy-groups:
              - name: Main
                type: select
                proxies: [HK-VLESS, JP-Trojan, SG-SS, DIRECT]
            rules:
              - DOMAIN-SUFFIX,corp.internal,DIRECT
              - IP-CIDR,198.51.100.0/24,Main,no-resolve
              - MATCH,Main
            """;
        const string mainCfg = """
            mixed-port: 17890
            mode: rule
            log-level: info
            ipv6: false
            prepend-rules:
              - DOMAIN,priority.example,DIRECT
            """;

        const int ThreadCount = 8;
        var outputs = new (string Yaml, int Nodes, int Rules, string Hash)[ThreadCount];
        var errors = new Exception?[ThreadCount];
        using var startGate = new ManualResetEventSlim(false);
        var threads = new Thread[ThreadCount];
        for (var t = 0; t < ThreadCount; t++)
        {
            var idx = t;
            threads[t] = new Thread(() =>
            {
                try
                {
                    startGate.Wait();
                    (string Yaml, int Nodes, int Rules, string Hash) last = default;
                    for (var iter = 0; iter < 5; iter++)
                    {
                        var parsed = ClashYamlParser.Parse(clashYaml);
                        var sub = new HydratedSubscription
                        {
                            Id = "mt-sub",
                            Name = "MT",
                            Format = "clash",
                            Nodes = parsed.Nodes,
                            PolicyGroups = parsed.PolicyGroups,
                            ClashRules = parsed.Rules,
                            ClashHosts = parsed.Hosts,
                            ClashDns = parsed.Dns
                        };
                        var hash = ModelFingerprints.ConfigFingerprint(sub);
                        var built = CoreConfigBuilder.Build(sub, new CoreConfigBuildOptions
                        {
                            Settings = new AppSettings
                            {
                                UseBuiltinRules = false,
                                UseProfileDns = true,
                                MainConfigYaml = mainCfg
                            },
                            ClashApiSecret = "mt-api-secret"
                        });
                        last = (built.Yaml, parsed.Nodes.Count, built.GeneratedRules, hash);
                    }
                    outputs[idx] = last;
                }
                catch (Exception ex)
                {
                    errors[idx] = ex;
                }
            }) { IsBackground = true };
            threads[t].Start();
        }
        startGate.Set();
        foreach (var thread in threads) Assert.True(thread.Join(TimeSpan.FromSeconds(15)));

        for (var t = 0; t < ThreadCount; t++)
        {
            Assert.Null(errors[t]);
            Assert.Equal(3, outputs[t].Nodes);
            Assert.True(outputs[t].Rules >= 4);
            Assert.Equal(outputs[0].Yaml, outputs[t].Yaml);
            Assert.Equal(outputs[0].Hash, outputs[t].Hash);
            Assert.Contains("DOMAIN,priority.example,DIRECT", outputs[t].Yaml);
            Assert.Contains("secret: mt-api-secret", outputs[t].Yaml);
        }
    }

    [Fact]
    public async Task OperationCoordinator_ThrowingCancellationCallback_IsolatesFaultCancelsAllSlotsAndRunsLatest()
    {
        using var ops = new OperationCoordinator();
        const string lane = "test-cancel-isolation";
        var op1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var op1CallbackRan = false;
        var op2BodyRan = false;

        var op1Task = ops.RunExclusiveAsync(lane, async ct =>
        {
            using var reg = ct.Register(() =>
            {
                op1CallbackRan = true;
                throw new InvalidOperationException("Simulated cancellation callback fault");
            });
            op1Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }, cancelInFlight: false);

        await op1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Enqueue a second slot with cancelInFlight: false so ActiveSlots holds [slot1, slot2].
        var op2Task = ops.RunExclusiveAsync(lane, _ =>
        {
            op2BodyRan = true;
            return Task.CompletedTask;
        }, cancelInFlight: false);

        // Superseding request must isolate slot1's throwing callback, still cancel slot2, and complete cleanly.
        var latestResult = await ops.RunLatestAsync(lane, _ => Task.FromResult("latest-ok"))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("latest-ok", latestResult);
        Assert.True(op1CallbackRan);
        Assert.False(op2BodyRan);
        await Assert.ThrowsAsync<OperationSupersededException>(() => op1Task);
        await Assert.ThrowsAsync<OperationSupersededException>(() => op2Task);
        Assert.False(ops.IsLaneBusy(lane));
    }

    [Fact]
    public void Win32Native_WtsAndSessionConstants_MatchWin32Abi()
    {
        Assert.Equal(0x02B1u, Win32Native.WM_WTSSESSION_CHANGE);
        Assert.Equal(0x0215u, Win32Native.WM_CAPTURECHANGED);
        Assert.Equal(0x1000, Win32Native.SM_REMOTESESSION);
        Assert.Equal(0u, Win32Native.NOTIFY_FOR_THIS_SESSION);
        Assert.Equal((nuint)0x1, Win32Native.WTS_CONSOLE_CONNECT);
        Assert.Equal((nuint)0x2, Win32Native.WTS_CONSOLE_DISCONNECT);
        Assert.Equal((nuint)0x3, Win32Native.WTS_REMOTE_CONNECT);
        Assert.Equal((nuint)0x4, Win32Native.WTS_REMOTE_DISCONNECT);
        Assert.Equal((nuint)0x7, Win32Native.WTS_SESSION_LOCK);
        Assert.Equal((nuint)0x8, Win32Native.WTS_SESSION_UNLOCK);

        const BindingFlags PubStatic = BindingFlags.Public | BindingFlags.Static;
        Assert.NotNull(typeof(Win32Native).GetMethod(nameof(Win32Native.WTSRegisterSessionNotification), PubStatic));
        Assert.NotNull(typeof(Win32Native).GetMethod(nameof(Win32Native.WTSUnRegisterSessionNotification), PubStatic));
        Assert.NotNull(typeof(Win32Native).GetMethod(nameof(Win32Native.GetSystemMetrics), PubStatic));
    }

    private static byte[] BuildValidFgdStub(ulong buildUnixSec = 1_700_001_000UL)
    {
        var bytes = new byte[64];
        "FGD\x01"u8.CopyTo(bytes);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32, 8), (ulong)bytes.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(40, 8), buildUnixSec);
        return bytes;
    }

    [Fact]
    public async Task UpdateService_BackgroundGeoUpdate_CancelInFlightFalse_DoesNotSupersedeActiveLifecycleOperation()
    {
        var dir = Path.Combine(_tempDir, "bg-geo-no-supersede");
        var noBin = Path.Combine(dir, "no-bin");
        Directory.CreateDirectory(noBin);

        using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new NoOpSystemProxyBackend());
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "en";
            s.ClashApiPort = 49151;
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
        });
        ctrl.SetBackgroundDeepSleep(true);
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-bg-geo",
            Name = "BgGeoSub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "G1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
        }, makeActiveIfNone: true);
        Directory.CreateDirectory(ctrl.Core.CoreDataDirectory);
        File.WriteAllBytes(ctrl.Core.FletchGeoDataPath, BuildValidFgdStub());

        // Part 1: Background geo update (cancelInFlight: false) must wait politely without cancelling active lifecycle work.
        var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseActive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeWasCancelled = false;

        var activeTask = ctrl.Runtime.RunLifecycleAsync(async opCt =>
        {
            using var _ = opCt.Register(() => Volatile.Write(ref activeWasCancelled, true));
            activeEntered.TrySetResult();
            await releaseActive.Task;
            opCt.ThrowIfCancellationRequested();
        });
        await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var geoHookEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var geoEnteredLane = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var geoSawInLane = false;

        ctrl.Updates.UpdateGeoDataTestHook = async (beforeCommitAsync, _) =>
        {
            geoHookEntered.TrySetResult();
            Assert.False(ctrl.Runtime.IsInLifecycleLane);
            await beforeCommitAsync!();
            geoSawInLane = ctrl.Runtime.IsInLifecycleLane;
            geoEnteredLane.TrySetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ctrl.Runtime.RunLifecycleAsync(_ => Task.CompletedTask));
        };

        var bgGeoTask = ctrl.UpdateGeoDataSafelyAsync(progress: null, ct: default, cancelInFlight: false);
        await geoHookEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);

        Assert.False(Volatile.Read(ref activeWasCancelled));
        Assert.False(geoEnteredLane.Task.IsCompleted);

        releaseActive.TrySetResult();
        await activeTask.WaitAsync(TimeSpan.FromSeconds(5));
        await bgGeoTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(geoEnteredLane.Task.IsCompletedSuccessfully);
        Assert.True(geoSawInLane);
        Assert.Equal(1, ctrl.Runtime.ReentrancyViolationCount);
        Assert.False(ctrl.Runtime.IsInLifecycleLane);
        Assert.False(ctrl.Runtime.IsLifecycleBusy);

        // Part 2: Guard token propagates into StartCoreUnlockedAsync so a user lifecycle click cancels it promptly.
        var startCount = 0;
        var restartEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restartSawInLane = false;
        var restartWasCancelled = false;

        ctrl.Runtime.StartCoreTestHook = async (_, startCt) =>
        {
            if (Interlocked.Increment(ref startCount) == 1)
            {
                ctrl.Runtime.ForceCoreRunningForTest = true;
                return;
            }
            restartSawInLane = ctrl.Runtime.IsInLifecycleLane;
            restartEntered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, startCt); }
            catch (OperationCanceledException)
            {
                Volatile.Write(ref restartWasCancelled, true);
                throw;
            }
        };
        ctrl.Runtime.StopCoreTestHook = () =>
        {
            ctrl.Runtime.ForceCoreRunningForTest = false;
            return Task.CompletedTask;
        };

        await ctrl.StartCoreAsync();

        ctrl.Updates.UpdateGeoDataTestHook = async (beforeCommitAsync, _) =>
        {
            await beforeCommitAsync!();
        };

        var geoWithRestartTask = ctrl.UpdateGeoDataSafelyAsync(progress: null, ct: default, cancelInFlight: false);
        await restartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var userOpRan = false;
        var userOpTask = ctrl.Runtime.RunLifecycleAsync(_ =>
        {
            userOpRan = true;
            return Task.CompletedTask;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            geoWithRestartTask.WaitAsync(TimeSpan.FromSeconds(5)));
        await userOpTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(restartSawInLane);
        Assert.True(Volatile.Read(ref restartWasCancelled));
        Assert.True(userOpRan);
        Assert.False(ctrl.Runtime.IsInLifecycleLane);
        Assert.False(ctrl.Runtime.IsLifecycleBusy);
        ctrl.Runtime.ForceCoreRunningForTest = false;
    }
}
