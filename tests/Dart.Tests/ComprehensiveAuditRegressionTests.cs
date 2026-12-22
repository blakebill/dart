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

public sealed class ComprehensiveAuditRegressionTests : IDisposable
{
    private readonly string _tempDir;

    public ComprehensiveAuditRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dart-comp-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void ProxyProviderValidator_RejectsWindowsDeviceNamesTrailingDotsSpacesAndControlChars()
    {
        Assert.Null(ProxyProviderValidator.SafeProviderPath("providers/CON.yaml"));
        Assert.Null(ProxyProviderValidator.SafeProviderPath("providers/nul.yaml"));
        Assert.Null(ProxyProviderValidator.SafeProviderPath("providers/LPT1.txt"));
        Assert.Null(ProxyProviderValidator.SafeProviderPath("providers/com9.list"));
        Assert.Null(ProxyProviderValidator.SafeProviderPath("providers/foo. "));
        Assert.Null(ProxyProviderValidator.SafeProviderPath("providers/foo."));
        Assert.Null(ProxyProviderValidator.SafeProviderPath("providers/ leading.yaml"));
        Assert.Equal("providers/trailing.yaml", ProxyProviderValidator.SafeProviderPath("providers/trailing.yaml "));
        Assert.Null(ProxyProviderValidator.SafeProviderPath("providers/sub /a.yaml"));
        Assert.Null(ProxyProviderValidator.SafeProviderPath("providers/bad\u0001.yaml"));
        Assert.Equal("providers/valid-sub.yaml", ProxyProviderValidator.SafeProviderPath("./providers/valid-sub.yaml"));
    }

    [Fact]
    public void AppStore_SafeIdCaseSafety_DnsValidation_Ipv6NodeNormalization_AndBase64RawDnsRehydration()
    {
        // 1. SafeId must hash mixed-case IDs so Windows case-insensitive filesystem never collides "SubA" with "suba"
        Assert.Equal("sub_a-1", AppStore.SafeId("sub_a-1"));
        var upperHash = AppStore.SafeId("SubA");
        var lowerId = AppStore.SafeId("suba");
        Assert.NotEqual(upperHash, lowerId);
        Assert.Equal(32, upperHash.Length);

        // 2. IsValidDnsAddress must reject unsupported quic:// and bare integers without dot/colon
        Assert.False(AppStore.IsValidDnsAddress("quic://dns.adguard.com"));
        Assert.False(AppStore.IsValidDnsAddress("12345"));
        Assert.True(AppStore.IsValidDnsAddress("https://1.1.1.1/dns-query"));
        Assert.True(AppStore.IsValidDnsAddress("223.5.5.5"));
        Assert.True(AppStore.IsValidDnsAddress("2001:4860:4860::8888"));

        // 3. ValidateAndNormalizeCustomNode must strip IPv6 brackets
        var normNode = AppStore.ValidateAndNormalizeCustomNode(new CustomNodeRecord
        {
            Node = new ProxyNode
            {
                Name = "V6-Node",
                Type = "trojan",
                Server = "[2001:db8::1]",
                Port = 443,
                Password = "secret"
            }
        });
        Assert.Equal("2001:db8::1", normNode.Node.Server);

        // 4. GetSubscription lazy rehydration must decode Base64-wrapped Clash YAML .raw payloads
        var storeDir = Path.Combine(_tempDir, "store-rehydrate");
        var store = new AppStore(storeDir);
        const string clashYaml = """
            hosts:
              corp.internal: 10.1.2.3
            dns:
              enable: true
              nameserver:
                - https://1.1.1.1/dns-query
            proxies:
              - name: HK-1
                type: ss
                server: hk.example.com
                port: 8388
                cipher: aes-256-gcm
                password: secret
            """;
        var b64Raw = Convert.ToBase64String(Encoding.UTF8.GetBytes(clashYaml));
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "b64-sub",
            Name = "Base64 Raw Sub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK-1", Type = "ss", Server = "hk.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "secret" }],
            ClashHosts = [],
            ClashDns = null,
            Raw = b64Raw
        }, makeActiveIfNone: true);

        // Reload fresh AppStore instance so payload is read back from disk with lazy rehydration
        var reloadedStore = new AppStore(storeDir);
        var loaded = reloadedStore.GetSubscription("b64-sub");
        Assert.NotNull(loaded);
        Assert.True(loaded!.ClashHosts.TryGetValue("corp.internal", out var hostIps));
        Assert.Equal(["10.1.2.3"], hostIps);
        Assert.NotNull(loaded.ClashDns);
        Assert.Contains("https://1.1.1.1/dns-query", loaded.ClashDns!.Nameserver);

        // 5. Malicious traversal DataFile/RawFile in config.json must be stripped on load and never read outside profiles/
        File.WriteAllText(Path.Combine(storeDir, "outside.raw"), clashYaml);
        var cfgPath = Path.Combine(storeDir, "config.json");
        var cfgText = File.ReadAllText(cfgPath);
        cfgText = System.Text.RegularExpressions.Regex.Replace(cfgText, "\"dataFile\"\\s*:\\s*\"[^\"]+\"", "\"dataFile\":\"../outside.json\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        cfgText = System.Text.RegularExpressions.Regex.Replace(cfgText, "\"rawFile\"\\s*:\\s*\"[^\"]+\"", "\"rawFile\":\"../outside.raw\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        File.WriteAllText(cfgPath, cfgText);
        var repairedStore = new AppStore(storeDir);
        var subAfterRepair = repairedStore.GetSubscription("b64-sub", includeRaw: true);
        Assert.NotNull(subAfterRepair);
        Assert.Empty(subAfterRepair!.Nodes);
        Assert.Equal("", subAfterRepair.Raw);
    }

    [Fact]
    public void PolicyGroupNormalizer_PreservesBuiltinGroupRefsWhenHasBackend_AndExcludesRejectChineseLabels()
    {
        var nodes = new List<ProxyNode>
        {
            new() { Name = "HK-01", Type = "ss", Server = "1.1.1.1", Port = 443, Cipher = "aes-128-gcm", Password = "p" }
        };
        var groups = new List<PolicyGroup>
        {
            new()
            {
                Name = "CustomSelect",
                Type = "select",
                Members = ["GLOBAL", AppConstants.AutoGroup, AppConstants.SmartGroup, AppConstants.FallbackGroup, "HK-01"]
            }
        };

        var prepared = PolicyGroupNormalizer.PrepareSourcePolicyGroups(groups, ["HK-01"], []);
        var custom = Assert.Single(prepared);
        Assert.Contains(AppConstants.ProxyGroup, custom.Members);
        Assert.Contains(AppConstants.AutoGroup, custom.Members);
        Assert.Contains(AppConstants.SmartGroup, custom.Members);
        Assert.Contains(AppConstants.FallbackGroup, custom.Members);

        Assert.True(PolicyGroupNormalizer.IsExcludedSourcePick("🛑 广告拦截"));
        Assert.True(PolicyGroupNormalizer.IsExcludedSourcePick("拒绝连接"));
        Assert.False(PolicyGroupNormalizer.IsExcludedSourcePick("🇭🇰 香港 01"));
    }

    [Fact]
    public void Parsers_BomHandling_CjkBase64_Hysteria2DefaultPort_LegacySsQuery_HeadersString_LocalRules_VisualCols_AndFlags()
    {
        // 1. UTF-8 BOM + CJK Base64 subscription decode
        var ssLink = "ss://YWVzLTI1Ni1nY206cGFzcw@1.2.3.4:8388#%E9%A6%99%E6%B8%AF%E8%8A%82%E7%82%B901";
        var b64Sub = "\uFEFF" + Convert.ToBase64String(Encoding.UTF8.GetBytes($"# 香港线路订阅\n{ssLink}\n"));
        var parsedSub = SubscriptionService.ParseContent(b64Sub);
        Assert.Equal("links", parsedSub.Format);
        Assert.Single(parsedSub.Nodes);

        // 2. Portless Hysteria2 link defaults to 443; legacy full-Base64 SS preserves ?plugin=... with valueless boolean flag
        var hy2 = ShareLinkParser.ParseSingleLink("\uFEFFhy2://mysecret@hy.example.com?sni=hy.example.com#HY2Default");
        Assert.NotNull(hy2);
        Assert.Equal(443, hy2!.Port);

        var legacyBody = Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-256-gcm:pass@ss.example.com:8388"));
        var legacySs = ShareLinkParser.ParseSingleLink($"ss://{legacyBody}?plugin=v2ray-plugin%3Bmode%3Dwebsocket%3Btls#LegacyPlugin");
        Assert.NotNull(legacySs);
        Assert.Equal("v2ray-plugin", legacySs!.Plugin);
        Assert.NotNull(legacySs.PluginOpts);
        Assert.True(legacySs.PluginOpts!.TryGetValue("tls", out var tlsEl) && tlsEl.ValueKind == JsonValueKind.True);

        // 3. Shorthand host:port parser must reject bare IPv6 and pure-digit non-dotted hosts
        Assert.Null(ShareLinkParser.ParseSingleLink("2001:db8::1"));
        Assert.Null(ShareLinkParser.ParseSingleLink("123456:443"));

        // 4. ClashYamlParser must keep numeric HTTP headers values as JSON strings
        var yamlWithNumericHeader = """
            proxies:
              - name: WS-Header
                type: vmess
                server: ws.example.com
                port: 443
                uuid: 00000000-0000-0000-0000-000000000001
                alterId: 0
                cipher: auto
                network: ws
                ws-opts:
                  path: /ws
                  headers:
                    X-Version: 2
                    X-Flag: true
            """;
        var parsedYaml = ClashYamlParser.Parse(yamlWithNumericHeader);
        var wsNode = Assert.Single(parsedYaml.Nodes);
        Assert.NotNull(wsNode.RawProxy);
        var rawHeaders = wsNode.RawProxy!["ws-opts"].GetProperty("headers");
        Assert.Equal(JsonValueKind.String, rawHeaders.GetProperty("X-Version").ValueKind);
        Assert.Equal("2", rawHeaders.GetProperty("X-Version").GetString());
        Assert.Equal(JsonValueKind.String, rawHeaders.GetProperty("X-Flag").ValueKind);
        Assert.Equal("true", rawHeaders.GetProperty("X-Flag").GetString());

        // 5. LocalRulesEngine: BOM, YAML doc markers --- / ..., IP-ASN, and rejecting HTML/JSON error lines
        var ruleList = "\uFEFF---\n<html>502 Bad Gateway</html>\n{\"error\":\"not found\"}\n- IP-ASN,13335,no-resolve\nexample.com\n...\n";
        var rules = LocalRulesEngine.RuleListToClashRules(ruleList, "proxy");
        Assert.Contains($"IP-ASN,13335,{AppConstants.ProxyGroup},no-resolve", rules);
        Assert.Contains($"DOMAIN-SUFFIX,example.com,{AppConstants.ProxyGroup}", rules);
        Assert.DoesNotContain(rules, r => r.Contains("502", StringComparison.Ordinal) || r.Contains("error", StringComparison.Ordinal));

        // 6. SubscriptionService.SliceVisualCols: overflow safety + keycap, combining mark, and tag flag clusters
        Assert.Equal("abc", SubscriptionService.SliceVisualCols("abc", 0, int.MaxValue));
        Assert.Equal("bc", SubscriptionService.SliceVisualCols("abc", 1, int.MaxValue));
        Assert.Equal(2, SubscriptionService.MeasureVisualCols("1\uFE0F\u20E3"));
        Assert.Equal(1, SubscriptionService.MeasureVisualCols("e\u0301"));
        Assert.Equal(2, SubscriptionService.MeasureVisualCols("\U0001F3F4\U000E0067\U000E0062\U000E0065\U000E006E\U000E0067\U000E007F"));

        // 7. NodeRegionDetector: UK flag -> GB and unknown regional indicator pair ignored
        Assert.Equal("GB", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "\U0001F1FA\U0001F1F0 London-01", Server = "1.1.1.1", Port = 443 }));
        Assert.Equal("ZZ", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "\U0001F1FF\U0001F1FF Unknown-01", Server = "1.1.1.1", Port = 443 }));
    }

    [Fact]
    public void CoreConfigBuilder_YamlEscaping_HostsDedup_DnsFragmentDetour_EmptyReality_AnyTlsDuration_AndBootstrapPinning()
    {
        var profile = new HydratedSubscription
        {
            Id = "builder-comp-audit",
            Name = "Builder Comp Audit",
            Format = "clash",
            Nodes =
            [
                new ProxyNode
                {
                    Name = "y", // YAML 1.1 boolean scalar must be quoted
                    Type = "vless",
                    Server = "vless.example.com",
                    Port = 443,
                    Uuid = "00000000-0000-0000-0000-000000000001",
                    Tls = true,
                    Reality = new RealityOptions { PublicKey = "", ShortId = "" } // Empty placeholder must be stripped
                },
                new ProxyNode
                {
                    Name = "<AnyTLS>\u0007\u2028",
                    Type = "anytls",
                    Server = "anytls.example.com",
                    Port = 443,
                    Password = "secret",
                    RawProxy = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    {
                        ["idle-session-check-interval"] = JsonDocument.Parse("\"30s\"").RootElement.Clone()
                    }
                }
            ],
            ClashHosts = new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                ["Api.Example.COM"] = ["10.0.0.1"],
                ["api.example.com"] = ["10.0.0.2"]
            },
            ClashDns = new ProfileDnsConfig
            {
                Nameserver = ["https://1.1.1.1/dns-query#h3=true"],
                NameserverPolicy = new Dictionary<string, List<string>>(StringComparer.Ordinal)
                {
                    ["+.corp.example"] = ["https://dns.corp.example/dns-query#h3=true"],
                    ["+.overseas.example"] = ["https://1.1.1.1/dns-query#h3=true"]
                }
            }
        };

        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                EnableTun = true,
                UseProfileDns = true,
                EnableDnsOverride = false,
                ClashMode = "rule"
            },
            HasGeoData = false
        });

        Assert.Contains("name: 'y'", built.Yaml);
        Assert.DoesNotContain("reality-opts:", built.Yaml);
        Assert.Contains("idle-session-check-interval: 30", built.Yaml);
        Assert.Contains("\\x07", built.Yaml);
        Assert.Contains("\\u2028", built.Yaml);
        Assert.Contains("https://dns.corp.example/dns-query#DIRECT&h3=true", built.Yaml);
        Assert.Contains("https://1.1.1.1/dns-query#GLOBAL&h3=true", built.Yaml);

        // DescribeEffectiveDnsForHost must pin the private resolver's own hostname to bootstrap DNS (prevent recursion)
        var dnsSettings = new AppSettings { EnableTun = true, UseProfileDns = true, EnableDnsOverride = false, ClashMode = "rule" };
        var (resolver, detour, _) = CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, dnsSettings, "dns.corp.example", "DIRECT");
        Assert.DoesNotContain("dns.corp.example", resolver, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("DIRECT", detour);

        // Other hosts under +.corp.example still use the targeted private resolver
        var (appResolver, appDetour, _) = CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, dnsSettings, "app.corp.example", "DIRECT");
        Assert.Contains("dns.corp.example", appResolver, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("DIRECT", appDetour);
    }

    [Fact]
    public void RuntimeHelpers_TransitiveSort_ResetSessionEpoch_ToolboxNormalizeAndCustomNodeRedaction_AndUncPathRejection()
    {
        // 1. Transitive SortConnections with mixed valid & malformed Start timestamps
        var nowUtc = new DateTimeOffset(2026, 12, 8, 1, 0, 0, TimeSpan.Zero);
        var conns = new List<ConnectionItem>
        {
            new() { Id = "bad-b", Start = "not-a-timestamp-b" },
            new() { Id = "valid-early", Start = "2026-12-08T00:00:00Z" },
            new() { Id = "bad-a", Start = "not-a-timestamp-a" },
            new() { Id = "valid-late", Start = "2026-12-08T00:30:00Z" }
        };
        var sortedAsc = ConnectionAnalytics.SortConnections(conns, "time", descending: false, nowUtc);
        Assert.Equal(["bad-a", "bad-b", "valid-early", "valid-late"], sortedAsc.Select(static c => c.Id).ToList());

        // 2. ConnectionSnapshotService.ResetSession increments epoch and rejects stale in-flight ProcessRawResponse
        using var api = new ClashApiClient();
        var svc = new ConnectionSnapshotService(api);
        var first = svc.ProcessRawResponse(new ConnectionsResponse
        {
            Connections = [new ConnectionItem { Id = "c1", Start = "2026-12-08T00:00:00Z", Download = 100 }]
        }, nowUnixMs: 1_000, expectedResetEpoch: 0);
        Assert.Single(first.Rows);

        svc.ResetSession(); // epoch is now 1
        var stale = svc.ProcessRawResponse(new ConnectionsResponse
        {
            Connections = [new ConnectionItem { Id = "c2", Start = "2026-12-08T00:01:00Z", Download = 200 }]
        }, nowUnixMs: 2_000, expectedResetEpoch: 0);
        Assert.Empty(stale.Rows);

        // 3. ToolboxService.NormalizeTarget handles schemeless path, bracketed IPv6:port/path, and bare IPv6
        var (h1, p1, v1) = ToolboxService.NormalizeTarget("github.com/login?foo=1");
        Assert.Equal("github.com", h1);
        Assert.Null(p1);
        Assert.Null(v1);

        var (h2, p2, v2) = ToolboxService.NormalizeTarget("[2001:db8::1]:443/path");
        Assert.Equal("2001:db8::1", h2);
        Assert.Equal(443, p2);
        Assert.Equal(6, v2);

        var (h3, p3, v3) = ToolboxService.NormalizeTarget("2001:db8::1");
        Assert.Equal("2001:db8::1", h3);
        Assert.Null(p3);
        Assert.Equal(6, v3);

        // 4. ToolboxService.RedactForExport must also redact standalone custom node credentials
        var store = new AppStore(Path.Combine(_tempDir, "redact-custom"));
        store.SaveCustomNode(new CustomNodeRecord
        {
            Node = new ProxyNode
            {
                Name = "Standalone-1",
                Type = "vless",
                Server = "custom.secret.example",
                Port = 443,
                Uuid = "11111111-2222-3333-4444-555555555555",
                Password = "superSecretCustomNodePass999"
            }
        });
        using var core = new CoreManager(store);
        var toolbox = new ToolboxService(store, core, api, () => throw new NotSupportedException());
        var redacted = toolbox.RedactForExport("Leaked superSecretCustomNodePass999 and 11111111-2222-3333-4444-555555555555");
        Assert.DoesNotContain("superSecretCustomNodePass999", redacted);
        Assert.DoesNotContain("11111111-2222-3333-4444-555555555555", redacted);

        // 5. ElevatedTunHelperServer.ValidateStartRequest must reject UNC paths
        var uncOk = ElevatedTunHelperServer.ValidateStartRequest(new TunHelperStartRequest
        {
            BinPath = @"\\evil-server\share\fletch.exe",
            ConfigYamlPath = Path.Combine(_tempDir, "config.yaml"),
            CoreDataDirectory = _tempDir,
            RuntimeDirectory = _tempDir,
            EnableTun = true
        }, out var uncErr);
        Assert.False(uncOk);
        Assert.False(string.IsNullOrWhiteSpace(uncErr));
    }

    [Fact]
    public async Task SessionTrafficTotals_AccumulateAcrossDeepSleepStreamPauses_AndResetOnNewSession()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var trafficRound = 0;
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
                        var buf = new byte[4096];
                        var hdr = new StringBuilder();
                        while (!hdr.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                        {
                            var n = await stream.ReadAsync(buf, serverCts.Token);
                            if (n <= 0) return;
                            hdr.Append(Encoding.ASCII.GetString(buf, 0, n));
                        }
                        var firstLine = hdr.ToString().Split("\r\n")[0];
                        string body;
                        if (firstLine.Contains(" /connections ", StringComparison.Ordinal))
                        {
                            body = """{"uploadTotal":12000,"downloadTotal":53000,"connections":[]}""";
                        }
                        else
                        {
                            var round = Interlocked.Increment(ref trafficRound);
                            body = round == 1
                                ? "{\"up\":300,\"down\":1000}\n{\"up\":700,\"down\":2000}\n"
                                : "{\"up\":100,\"down\":500}\n";
                        }
                        var bytes = Encoding.UTF8.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
                        await stream.WriteAsync(bytes, serverCts.Token);
                        await stream.FlushAsync(serverCts.Token);
                        try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                        using var drainCts = new CancellationTokenSource(150);
                        try { while (await stream.ReadAsync(buf, drainCts.Token) > 0) { } } catch { }
                    }
                });
            }
        });

        try
        {
            using var api = new ClashApiClient();
            api.Configure(port, "");
            var conns = new ConnectionSnapshotService(api);

            // 1. Foreground streaming: 2 ticks -> TotalUp=1000, TotalDown=3000
            var round1 = new List<TrafficSample>();
            using (var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                await api.StreamTrafficAsync(s =>
                {
                    round1.Add(s);
                    if (round1.Count >= 2) cts1.Cancel();
                }, cts1.Token);
            }
            Assert.Equal(2, round1.Count);
            Assert.Equal((1000L, 3000L), (round1[^1].TotalUp, round1[^1].TotalDown));

            // 2. Tray Deep Sleep: stream cancelled + TrimForBackground; kernel transfers +50,000 down / +11,000 up in background
            conns.TrimForBackground();
            Assert.Equal((1000L, 3000L), api.SessionTrafficTotals);

            // 3. Window restore: /connections syncs kernel authoritative totals (12,000 up / 53,000 down)
            var snap = await conns.GetSnapshotAsync();
            Assert.Equal(12000L, snap.Up);
            Assert.Equal(53000L, snap.Down);
            Assert.Equal((12000L, 53000L), api.SessionTrafficTotals);

            // 4. Resumed /traffic stream continues from 12,000 / 53,000 instead of resetting to 0
            TrafficSample? resumed = null;
            using (var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                await api.StreamTrafficAsync(s =>
                {
                    resumed = s;
                    cts2.Cancel();
                }, cts2.Token);
            }
            Assert.NotNull(resumed);
            Assert.Equal(12100L, resumed!.Value.TotalUp);
            Assert.Equal(53500L, resumed.Value.TotalDown);

            // 5. Stopping core resets totals cleanly for the next kernel session
            api.ResetSessionTraffic();
            Assert.Equal((0L, 0L), api.SessionTrafficTotals);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    private sealed class DelayedLoopbackHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(20));
        private readonly Task _acceptTask;

        public int Port { get; }
        public TaskCompletionSource RequestReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DelayedLoopbackHttpServer(string responseBody, string contentType = "text/yaml; charset=utf-8")
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            var bodyBytes = Encoding.UTF8.GetBytes(responseBody);
            _acceptTask = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                    catch { break; }
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (client)
                            await using (var stream = client.GetStream())
                            {
                                var buf = new byte[4096];
                                var hdr = new StringBuilder();
                                while (!hdr.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                                {
                                    var n = await stream.ReadAsync(buf, _cts.Token);
                                    if (n <= 0) return;
                                    hdr.Append(Encoding.ASCII.GetString(buf, 0, n));
                                }
                                RequestReceived.TrySetResult();
                                await ReleaseResponse.Task.WaitAsync(_cts.Token);
                                var head = Encoding.ASCII.GetBytes(
                                    $"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\n" +
                                    $"Content-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
                                await stream.WriteAsync(head, _cts.Token);
                                await stream.WriteAsync(bodyBytes, _cts.Token);
                                await stream.FlushAsync(_cts.Token);
                                try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                                using var drainCts = new CancellationTokenSource(150);
                                try { while (await stream.ReadAsync(buf, drainCts.Token) > 0) { } } catch { }
                            }
                        }
                        catch { }
                    });
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            ReleaseResponse.TrySetCanceled();
            _cts.Cancel();
            _listener.Stop();
            try { await _acceptTask; } catch { }
            _cts.Dispose();
        }
    }

    private static (int PortA, int PortB) AllocateTwoFreePorts()
    {
        using var a = new TcpListener(IPAddress.Loopback, 0);
        using var b = new TcpListener(IPAddress.Loopback, 0);
        a.Start();
        b.Start();
        return (((IPEndPoint)a.LocalEndpoint).Port, ((IPEndPoint)b.LocalEndpoint).Port);
    }

    private static string? ResolveBundledBinDirectory()
    {
        var cur = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && cur != null; i++, cur = cur.Parent)
        {
            var binDir = Path.Combine(cur.FullName, "bin");
            if (File.Exists(Path.Combine(binDir, "fletch", AppConstants.FletchBinaryName))) return binDir;
        }
        return null;
    }

    private DartController CreateIsolatedController(string name, out int dummyNodePort)
    {
        var dir = Path.Combine(_tempDir, name);
        var ctrl = new DartController(dir, bundledBinDirectory: ResolveBundledBinDirectory());
        var (mixedPort, apiPort) = AllocateTwoFreePorts();
        dummyNodePort = AllocateTwoFreePorts().PortA;
        ctrl.Store.UpdateSettings(s =>
        {
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiPort;
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.BlockQuic = false;
            s.Language = "en";
        });
        return ctrl;
    }

    [Fact]
    public async Task RefreshSubscriptionAsync_ConcurrentDeleteViaControllerAndStore_NeverResurrectsSubscription()
    {
        const string updatedYaml = """
            proxies:
              - name: Refreshed-HK-01
                type: socks5
                server: 127.0.0.1
                port: 1080
            """;

        // (a) Concurrent delete via DartController.RemoveSubscriptionAsync cancels in-flight refresh & never resurrects
        var dirA = Path.Combine(_tempDir, "bug2-ctrl-remove");
        await using (var serverA = new DelayedLoopbackHttpServer(updatedYaml))
        using (var ctrlA = new DartController(dirA))
        {
            var subA = ctrlA.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-delete-ctrl",
                Name = "Delete Via Ctrl",
                Url = $"http://127.0.0.1:{serverA.Port}/sub",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Old-Node", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);

            var refreshTask = ctrlA.RefreshSubscriptionAsync(subA.Id);
            await serverA.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(await ctrlA.RemoveSubscriptionAsync(subA.Id));
            serverA.ReleaseResponse.TrySetResult();

            var ex = await Assert.ThrowsAnyAsync<Exception>(() => refreshTask);
            Assert.True(ex is OperationCanceledException or KeyNotFoundException, $"Unexpected exception: {ex}");
            Assert.Null(ctrlA.Store.GetSubscriptionMetadata(subA.Id));
            Assert.Null(ctrlA.Store.GetSubscription(subA.Id, includeRaw: true));
            Assert.Empty(ctrlA.Store.ListSubscriptions());
            Assert.False(ctrlA.History.Has(subA.Id));
            Assert.Null(new AppStore(dirA).GetSubscriptionMetadata(subA.Id));
        }

        // (b) Concurrent direct AppStore.RemoveSubscription blocks commit resurrection even when HTTP succeeds
        var dirB = Path.Combine(_tempDir, "bug2-store-remove");
        await using (var serverB = new DelayedLoopbackHttpServer(updatedYaml))
        using (var ctrlB = new DartController(dirB))
        {
            var subB = ctrlB.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-delete-store",
                Name = "Delete Via Store",
                Url = $"http://127.0.0.1:{serverB.Port}/sub",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Old-Node", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);

            var refreshTask = ctrlB.RefreshSubscriptionAsync(subB.Id);
            await serverB.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(ctrlB.Store.RemoveSubscription(subB.Id));
            serverB.ReleaseResponse.TrySetResult();

            await Assert.ThrowsAsync<KeyNotFoundException>(() => refreshTask);
            Assert.Null(ctrlB.Store.GetSubscriptionMetadata(subB.Id));
            Assert.Null(ctrlB.Store.GetSubscription(subB.Id, includeRaw: true));
            Assert.Empty(ctrlB.Store.ListSubscriptions());
            Assert.False(ctrlB.History.Has(subB.Id));
            Assert.Null(new AppStore(dirB).GetSubscriptionMetadata(subB.Id));
        }

        // (c) Concurrent direct AppStore.RemoveCustomRuleSet during RefreshRemoteRuleSetAsync never resurrects
        var dirC = Path.Combine(_tempDir, "bug2-crs-remove");
        await using (var serverC = new DelayedLoopbackHttpServer("example.com\nopenai.com\n", "text/plain; charset=utf-8"))
        using (var ctrlC = new DartController(dirC))
        {
            var crs = ctrlC.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "crs-delete-race",
                Name = "Race Rule Set",
                Url = $"http://127.0.0.1:{serverC.Port}/rules.list",
                Target = "proxy",
                Enabled = true,
                Rules = [$"DOMAIN-SUFFIX,old.example,{AppConstants.ProxyGroup}"]
            });

            var refreshTask = ctrlC.RefreshRemoteRuleSetAsync(crs.Id);
            await serverC.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(ctrlC.Store.RemoveCustomRuleSet(crs.Id));
            serverC.ReleaseResponse.TrySetResult();

            await Assert.ThrowsAsync<KeyNotFoundException>(() => refreshTask);
            Assert.Null(ctrlC.Store.GetCustomRuleSet(crs.Id));
            Assert.Empty(ctrlC.Store.ListCustomRuleSets());
            Assert.Null(new AppStore(dirC).GetCustomRuleSet(crs.Id));
        }
    }

    [Fact]
    public async Task RefreshSubscriptionAsync_ConcurrentMetadataEdits_SurviveRefreshAndNodesUpdate()
    {
        const string updatedYaml = """
            proxies:
              - name: Updated-HK-01
                type: socks5
                server: 127.0.0.1
                port: 1080
              - name: Updated-JP-02
                type: socks5
                server: 127.0.0.1
                port: 1082
            """;

        // Sub-case A: editing Name, AutoUpdateMinutes, UpdateViaProxy (without changing Url) merges new nodes with edited metadata
        var dirA = Path.Combine(_tempDir, "d03-meta-merge");
        await using (var serverA = new DelayedLoopbackHttpServer(updatedYaml))
        using (var ctrlA = new DartController(dirA))
        {
            var urlA = $"http://127.0.0.1:{serverA.Port}/sub-v1";
            var subA = ctrlA.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-edit-merge",
                Name = "Original Name",
                Url = urlA,
                AutoUpdateMinutes = 0,
                UpdateViaProxy = false,
                FallbackNodes = [new FallbackNodeEntry { Name = "Updated-HK-01" }],
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Old-Node-01", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);

            var refreshTask = ctrlA.RefreshSubscriptionAsync(subA.Id);
            await serverA.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await ctrlA.UpdateSubscriptionMetadataAsync(subA.Id, "Renamed", urlA, 240, true);

            serverA.ReleaseResponse.TrySetResult();
            var summary = await refreshTask;

            Assert.True(summary.Changed);
            Assert.Equal(2, summary.NodesAfter);

            var live = ctrlA.Store.GetSubscription(subA.Id, includeRaw: true);
            Assert.NotNull(live);
            Assert.Equal(["Updated-HK-01", "Updated-JP-02"], live!.Nodes.Select(static n => n.Name).ToList());
            Assert.Equal("Renamed", live.Name);
            Assert.Equal(urlA, live.Url);
            Assert.Equal(240, live.AutoUpdateMinutes);
            Assert.True(live.UpdateViaProxy);
            Assert.Equal("Updated-HK-01", Assert.Single(live.FallbackNodes!).Name);

            var reloaded = new AppStore(dirA).GetSubscription(subA.Id, includeRaw: true);
            Assert.NotNull(reloaded);
            Assert.Equal(["Updated-HK-01", "Updated-JP-02"], reloaded!.Nodes.Select(static n => n.Name).ToList());
            Assert.Equal("Renamed", reloaded.Name);
            Assert.Equal(urlA, reloaded.Url);
            Assert.Equal(240, reloaded.AutoUpdateMinutes);
            Assert.True(reloaded.UpdateViaProxy);
        }

        // Sub-case B1: changing Url via UpdateSubscriptionMetadataAsync during refresh cancels & rejects old URL's nodes
        var dirB1 = Path.Combine(_tempDir, "d03-url-change-ctrl");
        await using (var serverB1 = new DelayedLoopbackHttpServer(updatedYaml))
        using (var ctrlB1 = new DartController(dirB1))
        {
            var oldUrl = $"http://127.0.0.1:{serverB1.Port}/sub-old";
            var newUrl = $"http://127.0.0.1:{serverB1.Port}/sub-new";
            var subB1 = ctrlB1.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-url-race-ctrl",
                Name = "Orig Ctrl",
                Url = oldUrl,
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Keep-Orig-01", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);

            var refreshTask = ctrlB1.RefreshSubscriptionAsync(subB1.Id);
            await serverB1.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await ctrlB1.UpdateSubscriptionMetadataAsync(subB1.Id, "Renamed NewUrl", newUrl, 60, true);
            serverB1.ReleaseResponse.TrySetResult();

            var ex = await Assert.ThrowsAnyAsync<Exception>(() => refreshTask);
            Assert.True(ex is OperationCanceledException or OperationSupersededException, $"Unexpected exception: {ex}");

            var live = ctrlB1.Store.GetSubscription(subB1.Id, includeRaw: true);
            Assert.NotNull(live);
            Assert.Equal("Renamed NewUrl", live!.Name);
            Assert.Equal(newUrl, live.Url);
            Assert.Equal(["Keep-Orig-01"], live.Nodes.Select(static n => n.Name).ToList());

            var reloaded = new AppStore(dirB1).GetSubscription(subB1.Id, includeRaw: true);
            Assert.Equal(newUrl, reloaded!.Url);
            Assert.Equal(["Keep-Orig-01"], reloaded.Nodes.Select(static n => n.Name).ToList());
        }

        // Sub-case B2: changing Url via direct Store.TryUpdateSubscriptionMetadata rejects old URL's nodes with OperationSupersededException
        var dirB2 = Path.Combine(_tempDir, "d03-url-change-store");
        await using (var serverB2 = new DelayedLoopbackHttpServer(updatedYaml))
        using (var ctrlB2 = new DartController(dirB2))
        {
            var oldUrl = $"http://127.0.0.1:{serverB2.Port}/sub-old";
            var newUrl = $"http://127.0.0.1:{serverB2.Port}/sub-new";
            var subB2 = ctrlB2.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-url-race-store",
                Name = "Orig Store",
                Url = oldUrl,
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Keep-Orig-02", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);

            var refreshTask = ctrlB2.RefreshSubscriptionAsync(subB2.Id);
            await serverB2.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(ctrlB2.Store.TryUpdateSubscriptionMetadata(subB2.Id, e =>
            {
                e.Name = "Store Changed Url";
                e.Url = newUrl;
            }));
            serverB2.ReleaseResponse.TrySetResult();

            await Assert.ThrowsAsync<OperationSupersededException>(() => refreshTask);

            var live = ctrlB2.Store.GetSubscription(subB2.Id, includeRaw: true);
            Assert.NotNull(live);
            Assert.Equal("Store Changed Url", live!.Name);
            Assert.Equal(newUrl, live.Url);
            Assert.Equal(["Keep-Orig-02"], live.Nodes.Select(static n => n.Name).ToList());
        }

        // Sub-case C: remote rule-set Name/Enabled merges cleanly; changing Url or Target rejects old downloaded rules
        var dirC = Path.Combine(_tempDir, "d03-crs-race");
        await using (var ruleServer = new DelayedLoopbackHttpServer("example.com\nopenai.com\n", "text/plain; charset=utf-8"))
        using (var ctrlC = new DartController(dirC))
        {
            var crs = ctrlC.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "crs-edit-merge",
                Name = "Original Rule",
                Url = $"http://127.0.0.1:{ruleServer.Port}/rules.list",
                Target = "proxy",
                Enabled = true,
                Rules = [$"DOMAIN-SUFFIX,old.example,{AppConstants.ProxyGroup}"]
            });

            var ruleRefresh = ctrlC.RefreshRemoteRuleSetAsync(crs.Id);
            await ruleServer.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var editedCrs = ctrlC.Store.GetCustomRuleSet(crs.Id)!;
            editedCrs.Name = "Renamed Rule";
            editedCrs.Enabled = false;
            ctrlC.Store.SaveCustomRuleSet(editedCrs);

            ruleServer.ReleaseResponse.TrySetResult();
            await ruleRefresh;

            var crsAfter = ctrlC.Store.GetCustomRuleSet(crs.Id);
            Assert.NotNull(crsAfter);
            Assert.Equal("Renamed Rule", crsAfter!.Name);
            Assert.False(crsAfter.Enabled);
            Assert.Contains($"DOMAIN-SUFFIX,example.com,{AppConstants.ProxyGroup}", crsAfter.Rules);
            Assert.Contains($"DOMAIN-SUFFIX,openai.com,{AppConstants.ProxyGroup}", crsAfter.Rules);
        }

        // Sub-case C2: changing remote rule-set Url via SaveRemoteRuleSetAsync rejects old downloaded rules
        await using (var ruleServerUrl = new DelayedLoopbackHttpServer("stale.example\n", "text/plain; charset=utf-8"))
        using (var ctrlC2 = new DartController(Path.Combine(_tempDir, "d03-crs-url-change")))
        {
            var newCrsUrl = $"http://127.0.0.1:{ruleServerUrl.Port}/rules-v2.list";
            var crsUrl = ctrlC2.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "crs-url-change",
                Name = "CRS Url",
                Url = $"http://127.0.0.1:{ruleServerUrl.Port}/rules-v1.list",
                Target = "proxy",
                Enabled = true,
                Rules = [$"DOMAIN-SUFFIX,keep.example,{AppConstants.ProxyGroup}"]
            });

            var refreshTask = ctrlC2.RefreshRemoteRuleSetAsync(crsUrl.Id);
            await ruleServerUrl.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var edit = ctrlC2.Store.GetCustomRuleSet(crsUrl.Id)!;
            edit.Url = newCrsUrl;
            await ctrlC2.SaveRemoteRuleSetAsync(edit);
            ruleServerUrl.ReleaseResponse.TrySetResult();

            var ex = await Assert.ThrowsAnyAsync<Exception>(() => refreshTask);
            Assert.True(ex is OperationCanceledException or OperationSupersededException, $"Unexpected exception: {ex}");

            var after = ctrlC2.Store.GetCustomRuleSet(crsUrl.Id)!;
            Assert.Equal(newCrsUrl, after.Url);
            Assert.Equal([$"DOMAIN-SUFFIX,keep.example,{AppConstants.ProxyGroup}"], after.Rules);
        }

        // Sub-case C3: changing remote rule-set Target via direct Store metadata update rejects old rules with OperationSupersededException
        await using (var ruleServerTarget = new DelayedLoopbackHttpServer("stale-target.example\n", "text/plain; charset=utf-8"))
        using (var ctrlC3 = new DartController(Path.Combine(_tempDir, "d03-crs-target-change")))
        {
            var crsTgt = ctrlC3.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "crs-target-change",
                Name = "CRS Target",
                Url = $"http://127.0.0.1:{ruleServerTarget.Port}/rules.list",
                Target = "proxy",
                Enabled = true,
                Rules = [$"DOMAIN-SUFFIX,keep-target.example,{AppConstants.ProxyGroup}"]
            });

            var refreshTask = ctrlC3.RefreshRemoteRuleSetAsync(crsTgt.Id);
            await ruleServerTarget.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(ctrlC3.Store.TryUpdateCustomRuleSetMetadata(crsTgt.Id, e => e.Target = "direct"));
            ruleServerTarget.ReleaseResponse.TrySetResult();

            await Assert.ThrowsAsync<OperationSupersededException>(() => refreshTask);

            var after = ctrlC3.Store.GetCustomRuleSet(crsTgt.Id)!;
            Assert.Equal("direct", after.Target);
            Assert.Equal([$"DOMAIN-SUFFIX,keep-target.example,{AppConstants.ProxyGroup}"], after.Rules);
        }
    }

    [Fact]
    public async Task RestoreSelectedBackupAsync_TamperedBackupThrows_AndRecoversRunningCore()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var ctrl = CreateIsolatedController("d05-backup-recover", out var dummyPort);
        var bin = ctrl.Core.ResolveBinaryPath();
        Assert.True(!string.IsNullOrEmpty(bin) && File.Exists(bin), "Built fletch.exe not found.");

        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "d05-good-sub",
            Name = "Backup Good Sub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Socks-1", Type = "socks5", Server = "127.0.0.1", Port = dummyPort }]
        }, makeActiveIfNone: true);

        try
        {
            await ctrl.StartCoreAsync(cts.Token);
            Assert.True(ctrl.Core.IsRunning);
            var pidBefore = ctrl.Core.ProcessId;
            Assert.NotNull(pidBefore);

            // 1. Invalid token throws BEFORE stopping running core (zero downtime!)
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => ctrl.RestoreSelectedBackupAsync("invalid-or-expired-token", cts.Token));
            Assert.True(ctrl.Core.IsRunning);
            Assert.Equal(pidBefore, ctrl.Core.ProcessId);

            // 2. Tampered backup file throws BEFORE stopping running core (zero downtime!)
            var backupPath = Path.Combine(_tempDir, "d05-tampered-backup.json");
            ctrl.Backups.ExportBackup(backupPath);
            var summary = ctrl.Backups.SelectBackupFile(backupPath);
            File.AppendAllText(backupPath, "\n ");

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => ctrl.RestoreSelectedBackupAsync(summary.Token, cts.Token));
            Assert.True(ctrl.Core.IsRunning);
            Assert.Equal(pidBefore, ctrl.Core.ProcessId);

            // 3. Post-stop commit failure (locked config.json) restarts original core and recovers cleanly
            var validBackupPath = Path.Combine(_tempDir, "d05-valid-backup.json");
            ctrl.Backups.ExportBackup(validBackupPath);
            var validSummary = ctrl.Backups.SelectBackupFile(validBackupPath);

            using (new FileStream(ctrl.Store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var commitEx = await Assert.ThrowsAnyAsync<Exception>(
                    () => ctrl.RestoreSelectedBackupAsync(validSummary.Token, cts.Token));
                Assert.True(commitEx is IOException or UnauthorizedAccessException, $"Unexpected exception: {commitEx}");
            }

            Assert.True(ctrl.Core.IsRunning);
            Assert.NotNull(ctrl.Core.ProcessId);
            Assert.NotEqual(pidBefore, ctrl.Core.ProcessId);
            Assert.Equal("d05-good-sub", ctrl.Store.ActiveSubId);
            Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConsistencyState);

            // 4. Stopped core restoring a valid backup MUST stay stopped (never auto-starts)
            await ctrl.StopCoreAsync(true, cts.Token);
            Assert.False(ctrl.Core.IsRunning);

            var stoppedSummary = ctrl.Backups.SelectBackupFile(validBackupPath);
            var startErr = await ctrl.RestoreSelectedBackupAsync(stoppedSummary.Token, cts.Token);
            Assert.Null(startErr);
            Assert.False(ctrl.Core.IsRunning);
            Assert.Equal(CoreRuntimeState.Stopped, ctrl.RuntimeState);
            Assert.Equal(RuntimeConsistencyState.SavedPendingStart, ctrl.ConsistencyState);
        }
        finally
        {
            await ctrl.ShutdownAsync();
        }
    }

    [Fact]
    public async Task ActivateSubscriptionAsync_MissingProviderFailure_RollsBackActiveSubAndNodeOverrideAndKeepsCoreRunning()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var ctrl = CreateIsolatedController("bug6-activate-rollback", out var dummyPort);
        var bin = ctrl.Core.ResolveBinaryPath();
        Assert.True(!string.IsNullOrEmpty(bin) && File.Exists(bin), "Built fletch.exe not found.");

        var goodSub = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "bug6-good-sub",
            Name = "Good Sub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Good-Node-1", Type = "socks5", Server = "127.0.0.1", Port = dummyPort }]
        }, makeActiveIfNone: true);

        var badSub = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "bug6-bad-sub",
            Name = "Bad Sub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Bad-Node-1", Type = "socks5", Server = "127.0.0.1", Port = dummyPort }],
            ClashProxyProviders = new Dictionary<string, Dictionary<string, JsonElement>>(StringComparer.Ordinal)
            {
                ["missing-local"] = new(StringComparer.Ordinal)
                {
                    ["type"] = JsonSerializer.SerializeToElement("file"),
                    ["path"] = JsonSerializer.SerializeToElement("providers/does-not-exist.yaml")
                }
            }
        }, makeActiveIfNone: false);

        try
        {
            await ctrl.StartCoreAsync(cts.Token);
            Assert.True(ctrl.Core.IsRunning);

            var pinned = new ManagedNodeOverride
            {
                Name = "Good-Node-1",
                Group = AppConstants.SmartGroup,
                ProfileId = goodSub.Id
            };
            ctrl.Store.SetNodeOverride(pinned);

            await Assert.ThrowsAsync<FileNotFoundException>(
                () => ctrl.ActivateSubscriptionAsync(badSub.Id, cts.Token));

            Assert.Equal(goodSub.Id, ctrl.Store.ActiveSubId);
            var restoredPin = ctrl.Store.GetNodeOverride();
            Assert.NotNull(restoredPin);
            Assert.Equal(pinned.Name, restoredPin!.Name);
            Assert.Equal(pinned.Group, restoredPin.Group);
            Assert.Equal(pinned.ProfileId, restoredPin.ProfileId);
            Assert.True(ctrl.Core.IsRunning);
        }
        finally
        {
            await ctrl.ShutdownAsync();
        }
    }

    [Fact]
    public async Task SaveRawSubscriptionContentAndRollbackAsync_ApplyFailure_RollsBackProfileAndKeepsCoreRunning()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var ctrl = CreateIsolatedController("bug7-raw-rollback", out var dummyPort);
        var bin = ctrl.Core.ResolveBinaryPath();
        Assert.True(!string.IsNullOrEmpty(bin) && File.Exists(bin), "Built fletch.exe not found.");

        var origRaw = $"""
            proxies:
              - name: Orig-Node-1
                type: socks5
                server: 127.0.0.1
                port: {dummyPort}
            """;
        var parsedOrig = SubscriptionService.ParseContent(origRaw);
        var goodSub = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "bug7-good-sub",
            Name = "Good Raw Sub",
            Format = parsedOrig.Format,
            Nodes = parsedOrig.Nodes,
            Raw = origRaw
        }, makeActiveIfNone: true);

        var badRaw = $"""
            proxies:
              - name: Broken-Node-1
                type: socks5
                server: 127.0.0.1
                port: {dummyPort}
            proxy-providers:
              missing-local:
                type: file
                path: providers/missing-raw-provider.yaml
            """;

        try
        {
            await ctrl.StartCoreAsync(cts.Token);
            Assert.True(ctrl.Core.IsRunning);

            // Edit live metadata before raw save and verify failed save preserves live metadata + original payload
            ctrl.Store.UpdateSubscriptionMetadata(goodSub.Id, e =>
            {
                e.Name = "Live Edited Name";
                e.UpdateViaProxy = true;
                e.AutoUpdateMinutes = 180;
            });

            // 1. SaveRawSubscriptionContentAsync fails validation against missing local provider -> rolls back nodes & raw YAML
            await Assert.ThrowsAsync<FileNotFoundException>(
                () => ctrl.SaveRawSubscriptionContentAsync(goodSub.Id, badRaw, cts.Token));

            var afterRaw = ctrl.Store.GetSubscription(goodSub.Id, includeRaw: true);
            Assert.NotNull(afterRaw);
            Assert.Equal(["Orig-Node-1"], afterRaw!.Nodes.Select(static n => n.Name).ToList());
            Assert.Equal(origRaw, afterRaw.Raw);
            Assert.Empty(afterRaw.ClashProxyProviders);
            Assert.Equal("Live Edited Name", afterRaw.Name);
            Assert.True(afterRaw.UpdateViaProxy);
            Assert.Equal(180, afterRaw.AutoUpdateMinutes);
            Assert.False(ctrl.History.Has(goodSub.Id));
            Assert.True(ctrl.Core.IsRunning);

            // 2. RollbackSubscriptionAsync onto a history snapshot with missing local provider rolls back & keeps live metadata
            var parsedBad = SubscriptionService.ParseContent(badRaw);
            ctrl.History.Save(new HydratedSubscription
            {
                Id = goodSub.Id,
                Name = "Stale History Name",
                UpdateViaProxy = false,
                AutoUpdateMinutes = 15,
                Format = parsedBad.Format,
                Nodes = parsedBad.Nodes,
                ClashProxyProviders = parsedBad.ClashProxyProviders,
                Raw = badRaw
            });
            ctrl.Store.UpdateSubscriptionMetadata(goodSub.Id, e =>
            {
                e.Name = "Edited After History";
                e.UpdateViaProxy = true;
                e.AutoUpdateMinutes = 240;
            });

            await Assert.ThrowsAsync<FileNotFoundException>(
                () => ctrl.RollbackSubscriptionAsync(goodSub.Id, cts.Token));

            var afterRollback = ctrl.Store.GetSubscription(goodSub.Id, includeRaw: true);
            Assert.NotNull(afterRollback);
            Assert.Equal(["Orig-Node-1"], afterRollback!.Nodes.Select(static n => n.Name).ToList());
            Assert.Equal(origRaw, afterRollback.Raw);
            Assert.Empty(afterRollback.ClashProxyProviders);
            Assert.Equal("Edited After History", afterRollback.Name);
            Assert.True(afterRollback.UpdateViaProxy);
            Assert.Equal(240, afterRollback.AutoUpdateMinutes);
            Assert.True(ctrl.Core.IsRunning);
            var preservedHistory = ctrl.History.Load(goodSub.Id);
            Assert.NotNull(preservedHistory);
            Assert.Equal(["Broken-Node-1"], preservedHistory!.Nodes.Select(static n => n.Name).ToList());

            // 3. Successful RollbackSubscriptionAsync restores historical payload while preserving live metadata edits
            var prevValidRaw = $"""
                proxies:
                  - name: Prev-Valid-Node
                    type: socks5
                    server: 127.0.0.1
                    port: {dummyPort}
                """;
            var parsedValid = SubscriptionService.ParseContent(prevValidRaw);
            ctrl.History.Save(new HydratedSubscription
            {
                Id = goodSub.Id,
                Name = "Old Snapshot Name",
                UpdateViaProxy = false,
                AutoUpdateMinutes = 30,
                Format = parsedValid.Format,
                Nodes = parsedValid.Nodes,
                Raw = prevValidRaw
            });

            await ctrl.RollbackSubscriptionAsync(goodSub.Id, cts.Token);

            var afterSuccess = ctrl.Store.GetSubscription(goodSub.Id, includeRaw: true);
            Assert.NotNull(afterSuccess);
            Assert.Equal(["Prev-Valid-Node"], afterSuccess!.Nodes.Select(static n => n.Name).ToList());
            Assert.Equal(prevValidRaw, afterSuccess.Raw);
            Assert.Equal("Edited After History", afterSuccess.Name);
            Assert.True(afterSuccess.UpdateViaProxy);
            Assert.Equal(240, afterSuccess.AutoUpdateMinutes);
            Assert.True(ctrl.Core.IsRunning);
            var swappedHistory = ctrl.History.Load(goodSub.Id);
            Assert.NotNull(swappedHistory);
            Assert.Equal(["Orig-Node-1"], swappedHistory!.Nodes.Select(static n => n.Name).ToList());
        }
        finally
        {
            await ctrl.ShutdownAsync();
        }
    }

    private sealed class MockSystemProxyBackend : ISystemProxyBackend
    {
        private ProxyRegistrySnapshot _state;
        public bool FailRestore { get; set; }
        public bool FailDisable { get; set; }
        public MockSystemProxyBackend(ProxyRegistrySnapshot? initial = null) => _state = CloneSnap(initial ?? new());
        public ProxyRegistrySnapshot State => CloneSnap(_state);
        public ProxyRegistrySnapshot ReadSnapshot() => CloneSnap(_state);
        public void ApplyProxy(string server, string bypass) => _state = new ProxyRegistrySnapshot
        {
            Enable = new() { Exists = true, Value = "1" },
            Server = new() { Exists = true, Value = server },
            Override = new() { Exists = true, Value = bypass }
        };
        public void RestoreSnapshot(ProxyRegistrySnapshot snapshot)
        {
            if (FailRestore) throw new UnauthorizedAccessException("Injected registry restore failure.");
            _state = CloneSnap(snapshot);
        }
        public void DisableIfServerMatches(string server)
        {
            if (FailDisable) throw new UnauthorizedAccessException("Injected registry disable failure.");
            if (_state.Server.Exists && string.Equals(_state.Server.Value, server, StringComparison.OrdinalIgnoreCase))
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

    private static async Task<(string? RequestLine, string Body)> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[4096];
        using var ms = new MemoryStream();
        var headerEnd = -1;
        while (headerEnd < 0)
        {
            var n = await stream.ReadAsync(buf, ct);
            if (n <= 0) return (null, "");
            ms.Write(buf, 0, n);
            headerEnd = ms.GetBuffer().AsSpan(0, (int)ms.Length).IndexOf("\r\n\r\n"u8);
            if (ms.Length > 2 * 1024 * 1024) return (null, "");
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
        var bodyStart = headerEnd + 4;
        while ((int)ms.Length - bodyStart < contentLen)
        {
            var n = await stream.ReadAsync(buf, ct);
            if (n <= 0) break;
            ms.Write(buf, 0, n);
        }
        var bodyLen = Math.Min(contentLen, Math.Max(0, (int)ms.Length - bodyStart));
        var body = bodyLen > 0 ? Encoding.UTF8.GetString(ms.GetBuffer(), bodyStart, bodyLen) : "";
        return (headerText.Split("\r\n")[0], body);
    }

    private static async Task WriteHttpJsonResponseAsync(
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
        using var drainCts = new CancellationTokenSource(150);
        try { while (await stream.ReadAsync(drain, drainCts.Token) > 0) { } } catch { }
    }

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

    [Fact]
    public async Task R1_ApplySuccess_MustNotBlindlyCompleteUnrelatedUnverifiedPendingTransactions()
    {
        var dir = Path.Combine(_tempDir, "r1-apply-success-repro");
        using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-r1"));
        ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
        var sample = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sample",
            Name = "Sample",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Sample-1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
        }, makeActiveIfNone: true);
        Assert.Equal("sample", ctrl.Store.ActiveSubId);

        ctrl.AttachMockRunningCoreForTest(19090, initTopology: true);

        var protectedFilePath = Path.Combine(ctrl.Store.ProfilesDirectory, "other-protected.json");
        File.WriteAllText(protectedFilePath, """{"protected":true}""");

        var tx1 = ctrl.Transactions.Begin(
            "ActivateProfile", resourceId: "other", previousValue: "sample", targetValue: "other",
            phase: "RecoveryRequired", previousRevision: sample.ConfigHash, targetRevision: "hash-other-expected",
            requiresActiveProfile: true, failureReason: "Switch to other failed");
        var tx2 = ctrl.Transactions.Begin(
            "RestoreBackup", resourceId: "other", previousValue: "sample", targetValue: "other",
            phase: "RecoveryRequired", protectedFiles: ["other-protected.json"],
            previousRevision: sample.ConfigHash, targetRevision: "hash-backup-other",
            requiresActiveProfile: true, failureReason: "Backup restore failed");
        var tx3 = ctrl.Transactions.Begin(
            "SaveRawSubscription", resourceId: "other", previousValue: "hash-other-old", targetValue: "hash-other-new",
            phase: "RecoveryRequired", previousRevision: "hash-other-old", targetRevision: "hash-other-new",
            requiresActiveProfile: true, failureReason: "Save raw failed");
        var tx4 = ctrl.Transactions.Begin(
            "SwitchTunMode", resourceId: null, previousValue: "false", targetValue: "invalid-tun-val",
            phase: "RecoveryRequired", failureReason: "TUN switch failed");
        var tx5 = ctrl.Transactions.Begin(
            "FutureOperation", resourceId: "future-res", previousValue: "v1", targetValue: "v2",
            phase: "RecoveryRequired", failureReason: "Unsupported future op");

        ctrl.HotReloadTestHook = (_, _, _, _) => Task.FromResult(true);
        await ctrl.RetryApplyPendingConfigAsync();
        ctrl.HotReloadTestHook = null;

        var pending = ctrl.Transactions.ListPending();
        Assert.Equal(5, pending.Count);
        Assert.Contains(pending, r => r.TransactionId == tx1.TransactionId);
        Assert.Contains(pending, r => r.TransactionId == tx2.TransactionId);
        Assert.Contains(pending, r => r.TransactionId == tx3.TransactionId);
        Assert.Contains(pending, r => r.TransactionId == tx4.TransactionId);
        Assert.Contains(pending, r => r.TransactionId == tx5.TransactionId);

        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
        Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
        Assert.Equal(5, ctrl.PendingRecoveryCount);
        Assert.All(ctrl.RecoverySummary.Items, item => Assert.False(string.IsNullOrWhiteSpace(item.Reason)));
        Assert.False(ctrl.RecoverySummary.Items.Single(i => i.TransactionId == tx4.TransactionId).CanRetry);
        Assert.False(ctrl.RecoverySummary.Items.Single(i => i.TransactionId == tx5.TransactionId).CanRetry);

        var status = await ctrl.GetRuntimeStatusAsync();
        Assert.Equal("synced", status.ConfigApplyState);
        Assert.Equal("recovery-required", status.RecoveryState);
        Assert.Equal("recovery-required", status.ConsistencyState);
        Assert.Equal(5, status.PendingRecoveryCount);
        Assert.Equal(5, status.PendingRecoveryItems.Count);

        ctrl.Store.PruneOrphanPayloads();
        Assert.True(File.Exists(protectedFilePath), "Protected file referenced by pending RestoreBackup must survive PruneOrphanPayloads.");
    }

    [Fact]
    public async Task R1_MixedVerifiedAndUnverified_EdgeCases_AndRepeatedStartupApplyIdempotence()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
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
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var dir = Path.Combine(_tempDir, "r1-mixed-idempotent");
        var emptyBin = Path.Combine(_tempDir, "no-bin-r1-mixed");
        try
        {
            string txVerifiedId, txSameIdWrongVerId, txDiffIdSameHashId, txTunMismatchId, txFutureId;
            using (var ctrl = new DartController(dir, bundledBinDirectory: emptyBin))
            {
                ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
                var sample = ctrl.Store.SaveSubscription(new HydratedSubscription
                {
                    Id = "sample",
                    Name = "Sample",
                    Format = "clash",
                    Nodes = [new ProxyNode { Name = "Shared-Node", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
                }, makeActiveIfNone: true);
                var cloneSameHash = ctrl.Store.SaveSubscription(new HydratedSubscription
                {
                    Id = "other-same-hash",
                    Name = "Other Same Hash",
                    Format = "clash",
                    Nodes = [new ProxyNode { Name = "Shared-Node", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
                }, makeActiveIfNone: false);
                Assert.Equal(sample.ConfigHash, cloneSameHash.ConfigHash);

                ctrl.AttachMockRunningCoreForTest(port, initTopology: true);

                // 1 verified record + 4 distinct unverified edge-case records
                txVerifiedId = ctrl.Transactions.Begin(
                    "ActivateProfile", resourceId: "sample", previousValue: "other-same-hash", targetValue: "sample",
                    phase: "RecoveryRequired", targetRevision: sample.ConfigHash, requiresActiveProfile: true).TransactionId;
                txSameIdWrongVerId = ctrl.Transactions.Begin(
                    "ActivateProfile", resourceId: "sample", previousValue: "other-same-hash", targetValue: "sample",
                    phase: "RecoveryRequired", targetRevision: "stale-different-hash", requiresActiveProfile: true).TransactionId;
                txDiffIdSameHashId = ctrl.Transactions.Begin(
                    "ActivateProfile", resourceId: "other-same-hash", previousValue: "sample", targetValue: "other-same-hash",
                    phase: "RecoveryRequired", targetRevision: cloneSameHash.ConfigHash, requiresActiveProfile: true).TransactionId;
                txTunMismatchId = ctrl.Transactions.Begin(
                    "SwitchTunMode", resourceId: null, previousValue: "false", targetValue: "true",
                    phase: "RecoveryRequired").TransactionId;
                txFutureId = ctrl.Transactions.Begin(
                    "FutureOperation", resourceId: "future", targetValue: "sample", targetRevision: sample.ConfigHash,
                    phase: "RecoveryRequired").TransactionId;

                // First apply completes ONLY txVerifiedId; 4 unverified remain
                await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
                var after1 = ctrl.Transactions.ListPending();
                Assert.Equal(4, after1.Count);
                Assert.DoesNotContain(after1, r => r.TransactionId == txVerifiedId);
                Assert.Contains(after1, r => r.TransactionId == txSameIdWrongVerId);
                Assert.Contains(after1, r => r.TransactionId == txDiffIdSameHashId);
                Assert.Contains(after1, r => r.TransactionId == txTunMismatchId);
                Assert.Contains(after1, r => r.TransactionId == txFutureId);

                // Repeated apply + RetryApplyPendingConfigAsync are idempotent and never delete the 4 unverified records
                await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
                await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
                var afterRetry = ctrl.Transactions.ListPending();
                Assert.Equal(4, afterRetry.Count);
                Assert.All(afterRetry, static r => Assert.Equal(0, r.RetryCount));
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
                await ctrl.ShutdownAsync();
            }

            // Two consecutive startup reconciliations preserve all 4 unverified records & zero retry increments
            for (var boot = 1; boot <= 2; boot++)
            {
                using var ctrlBoot = new DartController(dir, bundledBinDirectory: emptyBin);
                await ctrlBoot.ReconcileStartupConsistencyAsync();
                var pendingBoot = ctrlBoot.Transactions.ListPending();
                Assert.Equal(4, pendingBoot.Count);
                Assert.DoesNotContain(pendingBoot, r => r.TransactionId == txVerifiedId);
                Assert.All(pendingBoot, static r => Assert.Equal(0, r.RetryCount));
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrlBoot.ConsistencyState);
                Assert.Equal(4, ctrlBoot.PendingRecoveryCount);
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
    public async Task R2_ApplySuccess_MustNotHidePendingUpdateGeoDataRecoveryBehindSynced()
    {
        var dir = Path.Combine(_tempDir, "r2-geodata-recovery-repro");
        using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-r2"));
        ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sample",
            Name = "Sample",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Sample-1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
        }, makeActiveIfNone: true);

        ctrl.AttachMockRunningCoreForTest(19091, initTopology: true);

        FileUtils.TryDelete(ctrl.Core.FletchGeoDataPath);
        var geoTx = ctrl.Transactions.Begin(
            "UpdateGeoData", resourceId: AppConstants.FletchGeoDataFileName,
            previousValue: null, targetValue: "sha256:expected-new-fgd-digest",
            phase: "RecoveryRequired",
            targetRevision: "sha256:expected-new-fgd-digest",
            failureReason: "GeoData update failed and previous backup missing");

        ctrl.HotReloadTestHook = (_, _, _, _) => Task.FromResult(true);
        await ctrl.RetryApplyPendingConfigAsync();
        ctrl.HotReloadTestHook = null;

        var pending = ctrl.Transactions.ListPending();
        var kept = Assert.Single(pending);
        Assert.Equal(geoTx.TransactionId, kept.TransactionId);
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
        Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
        Assert.Equal(1, ctrl.PendingRecoveryCount);

        var status = await ctrl.GetRuntimeStatusAsync();
        Assert.Equal("synced", status.ConfigApplyState);
        Assert.Equal("recovery-required", status.RecoveryState);
        Assert.Equal("recovery-required", status.ConsistencyState);
        Assert.Equal(1, status.PendingRecoveryCount);
        Assert.False(status.HasUnappliedChanges);
    }

    [Fact]
    public async Task R2_GeoDataRecovery_RestartPersistence_ConfigRetryIsolation_Completion_Faults_AndStoppedCoreGuard()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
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
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var dir = Path.Combine(_tempDir, "r2-full-lifecycle");
        var emptyBin = Path.Combine(_tempDir, "no-bin-r2-full");
        var oldFgd = CreateSyntheticFgdBytes(1_700_000_001);
        var targetFgd = CreateSyntheticFgdBytes(1_700_000_999);
        var targetSha = FileUtils.Sha256Hex(targetFgd);

        try
        {
            string geoTxId;
            using (var ctrl1 = new DartController(dir, bundledBinDirectory: emptyBin))
            {
                ctrl1.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
                ctrl1.Store.SaveSubscription(new HydratedSubscription
                {
                    Id = "sample",
                    Name = "Sample",
                    Format = "clash",
                    Nodes = [new ProxyNode { Name = "Sample-1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
                }, makeActiveIfNone: true);

                // Even with a VALID old fletch.fgd on disk, digest mismatch must keep UpdateGeoData pending!
                File.WriteAllBytes(ctrl1.Core.FletchGeoDataPath, oldFgd);
                geoTxId = ctrl1.Transactions.Begin(
                    "UpdateGeoData", resourceId: AppConstants.FletchGeoDataFileName,
                    previousValue: FileUtils.Sha256Hex(oldFgd), targetValue: $"sha256:{targetSha}",
                    phase: "RecoveryRequired", targetRevision: $"sha256:{targetSha}",
                    failureReason: "Previous GeoData update did not reach target digest").TransactionId;

                ctrl1.AttachMockRunningCoreForTest(port, initTopology: true);
                await ctrl1.RetryApplyPendingConfigAsync(serverCts.Token);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl1.ConfigApplyState);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl1.ConsistencyState);
                Assert.Equal(1, ctrl1.PendingRecoveryCount);

                // RetryApplyPendingConfigAsync reloads config but MUST NOT clear UpdateGeoData!
                await ctrl1.RetryApplyPendingConfigAsync(serverCts.Token);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl1.ConfigApplyState);
                Assert.False(ctrl1.HasUnappliedChanges);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl1.ConsistencyState);
                Assert.Single(ctrl1.Transactions.ListPending());
                await ctrl1.ShutdownAsync();
            }

            // Survives restart & reconciles fail-closed on read/write faults
            using (var ctrl2 = new DartController(dir, bundledBinDirectory: emptyBin))
            {
                await ctrl2.ReconcileStartupConsistencyAsync();
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl2.ConsistencyState);
                var kept = Assert.Single(ctrl2.Transactions.ListPending());
                Assert.Equal(geoTxId, kept.TransactionId);
                Assert.Equal(0, kept.RetryCount);

                // SimulatedReadFaultForTest -> MUST report Unknown, NEVER Healthy
                ctrl2.Transactions.SimulatedReadFaultForTest = () => new IOException("simulated read lock");
                var readFaultSnap = await ctrl2.ReconcilePendingRecoveryAsync(serverCts.Token);
                Assert.Equal(RecoveryHealthState.Unknown, readFaultSnap.State);
                Assert.Equal(RuntimeConsistencyState.Unknown, ctrl2.ConsistencyState);
                Assert.Equal("unknown", (await ctrl2.GetRuntimeStatusAsync(ct: serverCts.Token)).RecoveryState);
                ctrl2.Transactions.SimulatedReadFaultForTest = null;

                // Now place target fletch.fgd on disk, but inject SimulatedWriteFaultForTest -> MUST report Unknown & keep record!
                File.WriteAllBytes(ctrl2.Core.FletchGeoDataPath, targetFgd);
                ctrl2.Transactions.SimulatedWriteFaultForTest = () => new IOException("simulated write failure");
                var writeFaultSnap = await ctrl2.ReconcilePendingRecoveryAsync(serverCts.Token);
                Assert.Equal(RecoveryHealthState.Unknown, writeFaultSnap.State);
                Assert.Equal(RuntimeConsistencyState.Unknown, ctrl2.ConsistencyState);
                Assert.Equal(1, writeFaultSnap.PendingCount);
                Assert.Single(ctrl2.Transactions.ListPending());
                ctrl2.Transactions.SimulatedWriteFaultForTest = null;

                // Clear fault -> completing UpdateGeoData verification clears recovery to Healthy & Synced!
                var healthySnap = await ctrl2.ReconcilePendingRecoveryAsync(serverCts.Token);
                Assert.Equal(RecoveryHealthState.Healthy, healthySnap.State);
                Assert.Equal(0, healthySnap.PendingCount);
                Assert.Empty(ctrl2.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl2.ConsistencyState);
                var stHealthy = await ctrl2.GetRuntimeStatusAsync(ct: serverCts.Token);
                Assert.Equal("healthy", stHealthy.RecoveryState);
                Assert.Equal("synced", stHealthy.ConsistencyState);
                Assert.Equal(0, stHealthy.PendingRecoveryCount);

                // Stopped core MUST NEVER clear active-profile RecoveryRequired records!
                var sampleHash = ctrl2.Store.GetSubscriptionMetadata("sample")!.ConfigHash;
                ctrl2.Transactions.Begin("ActivateProfile", "sample", "prev", "sample", "RecoveryRequired",
                    targetRevision: sampleHash, requiresActiveProfile: true);
                ctrl2.Transactions.Begin("RestoreBackup", "sample", "prev", "sample", "RecoveryRequired",
                    targetRevision: sampleHash, requiresActiveProfile: true);
                ctrl2.Transactions.Begin("SaveRawSubscription", "sample", "prev-h", sampleHash, "RecoveryRequired",
                    targetRevision: sampleHash, requiresActiveProfile: true);
                ctrl2.Transactions.Begin("SwitchTunMode", null, "true", "false", "RecoveryRequired");

                await ctrl2.ReconcileStartupConsistencyAsync();
                Assert.Equal(4, ctrl2.Transactions.ListPending().Count);
                Assert.Equal(4, ctrl2.PendingRecoveryCount);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl2.ConsistencyState);

                var stoppedManual = await ctrl2.ReconcilePendingRecoveryAsync(serverCts.Token);
                Assert.Equal(RecoveryHealthState.RecoveryRequired, stoppedManual.State);
                Assert.Equal(4, stoppedManual.PendingCount);

                // RetryPendingRecoveryTransactionAsync on unsupported FutureOperation never clears it
                var futTx = ctrl2.Transactions.Begin("FutureOperation", "fut-1", "a", "b", "RecoveryRequired");
                var futRetrySnap = await ctrl2.RetryPendingRecoveryTransactionAsync(futTx.TransactionId, serverCts.Token);
                Assert.Equal(RecoveryHealthState.RecoveryRequired, futRetrySnap.State);
                Assert.Contains(ctrl2.Transactions.ListPending(), r => r.TransactionId == futTx.TransactionId);

                // With mock running core, RetryPendingRecoveryTransactionAsync on ActivateProfile recovers ONLY ActivateProfile (+ matching RestoreBackup/SaveRaw/SwitchTun) while keeping FutureOperation!
                ctrl2.AttachMockRunningCoreForTest(port, initTopology: true);
                var actTx = ctrl2.Transactions.ListPending().First(r => r.OperationType == "ActivateProfile");
                var actRetrySnap = await ctrl2.RetryPendingRecoveryTransactionAsync(actTx.TransactionId, serverCts.Token);
                Assert.Equal(RecoveryHealthState.RecoveryRequired, actRetrySnap.State);
                var onlyFuture = Assert.Single(ctrl2.Transactions.ListPending());
                Assert.Equal(futTx.TransactionId, onlyFuture.TransactionId);
                Assert.Equal(1, actRetrySnap.PendingCount);
                await ctrl2.ShutdownAsync();
            }

            // ShutdownAsync with unhealed proxy sets RecoveryState="recovery-required" without polluting ConfigApplyState,
            // and subsequent stopped-core ReconcilePendingRecoveryAsync clears RecoveryRequired cleanly to Synced/healthy
            var proxyDir = Path.Combine(_tempDir, "r2-shutdown-proxy-recovery");
            var origProxy = new ProxyRegistrySnapshot
            {
                Enable = new() { Exists = true, Value = "1" },
                Server = new() { Exists = true, Value = "corp-orig:8080" },
                Override = new() { Exists = true, Value = "<local>" }
            };
            var proxyBackend = new MockSystemProxyBackend(new ProxyRegistrySnapshot
            {
                Enable = new() { Exists = true, Value = "1" },
                Server = new() { Exists = true, Value = "127.0.0.1:7890" },
                Override = new() { Exists = true, Value = AppConstants.DefaultProxyBypass }
            })
            {
                FailRestore = true,
                FailDisable = true
            };
            using (var ctrlShutdown = new DartController(proxyDir, bundledBinDirectory: emptyBin, proxyBackend: proxyBackend))
            {
                ctrlShutdown.Store.UpdateSettings(s => s.Language = "en");
                ctrlShutdown.Store.SetSystemProxyOwnership("127.0.0.1:7890", origProxy);

                await ctrlShutdown.ShutdownAsync();
                Assert.True(ctrlShutdown.SystemProxy.HasPendingUnrestoredOwnership);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrlShutdown.ConsistencyState);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrlShutdown.ConfigApplyState);
                var stAfterShutdown = await ctrlShutdown.GetRuntimeStatusAsync();
                Assert.Equal("recovery-required", stAfterShutdown.RecoveryState);
                Assert.Equal("synced", stAfterShutdown.ConfigApplyState);
                Assert.Equal("recovery-required", stAfterShutdown.ConsistencyState);
            }
            proxyBackend.FailRestore = false;
            proxyBackend.FailDisable = false;
            using (var ctrlHealed = new DartController(proxyDir, bundledBinDirectory: emptyBin, proxyBackend: proxyBackend))
            {
                ctrlHealed.Store.UpdateSettings(s => s.Language = "en");
                ctrlHealed.ApplyTracker.SetState(RuntimeConsistencyState.RecoveryRequired, null);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrlHealed.ConfigApplyState);

                var healedSnap = await ctrlHealed.ReconcilePendingRecoveryAsync(serverCts.Token);
                Assert.Equal(RecoveryHealthState.Healthy, healedSnap.State);
                Assert.False(ctrlHealed.SystemProxy.HasPendingUnrestoredOwnership);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrlHealed.ConfigApplyState);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrlHealed.ConsistencyState);
                var stHealed = await ctrlHealed.GetRuntimeStatusAsync(ct: serverCts.Token);
                Assert.Equal("healthy", stHealed.RecoveryState);
                Assert.Equal("synced", stHealed.ConfigApplyState);
                Assert.Equal("synced", stHealed.ConsistencyState);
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
    public void R3_ConfigApplyTracker_PureSnapshots_GenerationAndSequenceGuards_AndLivePatchIsolation()
    {
        var srcSettings = new AppSettings { ClashMode = "rule", EnableTun = false, LogLevel = "info", Theme = "light", Language = "en" };
        var srcPin = new ManagedNodeOverride { ProfileId = "prof-a", Group = AppConstants.SmartGroup, Name = "Node-1" };
        var srcFallback = new List<FallbackNodeEntry> { new() { Name = "Node-1" } };
        var srcRuleSets = new List<EnabledRuleSetStamp> { new("crs-1", 1, 1, "proxy") };

        var snap1 = ConfigInputSnapshot.Create(
            "prof-a", "hash-a", srcFallback, customNodesVersion: 1, localRulesRevision: 1,
            srcRuleSets, srcSettings, "Node-1", srcPin);

        // 1. Snapshot immutability: mutating caller inputs MUST NOT alter frozen snapshot or fingerprint
        srcSettings.ClashMode = "global";
        srcPin.Name = "Mutated";
        srcFallback.Add(new FallbackNodeEntry { Name = "Node-2" });
        srcRuleSets.Add(new EnabledRuleSetStamp("crs-2", 2, 1, "direct"));
        Assert.Equal("rule", snap1.SettingsSnapshot.ClashMode);
        Assert.Equal("Node-1", snap1.NodeOverride?.Name);
        Assert.Single(snap1.FallbackNodes);
        Assert.Single(snap1.EnabledRuleSets);

        // 2. UI-only settings changes MUST NOT alter fingerprint or bump DesiredConfigVersion
        var tracker = new ConfigApplyTracker(snap1);
        var uiOnly = snap1.WithMutatedFields(mutateSettings: s =>
        {
            s.Language = "zh";
            s.Theme = "dark";
            s.Notifications = false;
            s.AutoLaunch = true;
            s.SilentStart = true;
            s.AutoSetSystemProxy = false;
            return s;
        });
        Assert.Equal(snap1.Fingerprint, uiOnly.Fingerprint);
        Assert.Equal(1L, tracker.SyncDesired(uiOnly).Version);

        // 3. v10 vs v11 interleaving: confirming v10 ticket when Store is already at v11 -> SavedNotApplied (Applied=v10, Desired=v11)
        var snapV10 = ConfigInputSnapshot.Create(
            "prof-a", "hash-a", snap1.FallbackNodes, customNodesVersion: 1, localRulesRevision: 2,
            snap1.EnabledRuleSets, snap1.SettingsSnapshot, "Node-1", snap1.NodeOverride);
        var (stampedV10, v10) = tracker.SyncDesired(snapV10);
        Assert.Equal(2L, v10);
        var ticketV10 = tracker.CreateTicket(stampedV10, null, targetCoreGen: 1);

        var snapV11 = ConfigInputSnapshot.Create(
            "prof-b", "hash-b", snap1.FallbackNodes, customNodesVersion: 2, localRulesRevision: 3,
            snap1.EnabledRuleSets, new AppSettings { ClashMode = "global", EnableTun = true }, "Node-2", null);
        var (stampedV11, v11) = tracker.SyncDesired(snapV11);
        Assert.Equal(3L, v11);

        Assert.True(tracker.TryConfirmApplied(ticketV10, currentCoreGen: 1, stampedV11, isEn: true, out var st10, out var matched10));
        Assert.False(matched10);
        Assert.Equal(RuntimeConsistencyState.SavedNotApplied, st10.State);
        Assert.Equal(v10, st10.AppliedVersion);
        Assert.Equal(v11, st10.DesiredVersion);
        Assert.True(st10.HasUnappliedChanges);
        // Applied metadata MUST come strictly from ticketV10.InputSnapshot, NEVER from stampedV11
        Assert.Equal("prof-a", st10.AppliedProfileId);
        Assert.Equal("hash-a", st10.AppliedConfigHash);
        Assert.Equal("rule", st10.AppliedClashMode);
        Assert.Equal("Node-1", st10.AppliedSelectedNode);
        Assert.Equal(false, st10.AppliedEnableTun);

        // 4. Live patch isolation: patching ClashMode & SelectedNode while localRulesRevision/profile differ keeps SavedNotApplied
        var desiredAfterLive = stampedV11.WithMutatedFields(
            mutateSettings: s => { s.ClashMode = "direct"; return s; }, selectedNode: "Node-Live");
        Assert.True(tracker.TryConfirmLivePatch(
            expectedCoreGen: 1, currentCoreGen: 1,
            mutateSingleField: s => s.WithMutatedFields(mutateSettings: cfg => { cfg.ClashMode = "direct"; return cfg; }),
            desiredAfterLive, isEn: true, out var stLiveMode));
        Assert.Equal("direct", stLiveMode.AppliedClashMode);
        Assert.Equal(RuntimeConsistencyState.SavedNotApplied, stLiveMode.State);
        Assert.Equal(v10, stLiveMode.AppliedVersion);
        Assert.True(stLiveMode.HasUnappliedChanges);

        Assert.True(tracker.TryConfirmLivePatch(
            expectedCoreGen: 1, currentCoreGen: 1,
            mutateSingleField: s => s.WithMutatedFields(selectedNode: "Node-Live"),
            desiredAfterLive, isEn: true, out var stLiveNode));
        Assert.Equal("Node-Live", stLiveNode.AppliedSelectedNode);
        Assert.Equal(RuntimeConsistencyState.SavedNotApplied, stLiveNode.State);
        Assert.Equal(v10, stLiveNode.AppliedVersion);
        Assert.True(stLiveNode.HasUnappliedChanges);

        // Live patch with stale CoreGeneration is rejected
        Assert.False(tracker.TryConfirmLivePatch(
            expectedCoreGen: 1, currentCoreGen: 2,
            mutateSingleField: s => s.WithMutatedFields(selectedNode: "Stale-Gen-Node"),
            desiredAfterLive, isEn: true, out _));
        Assert.Equal("Node-Live", tracker.AppliedSelectedNode);

        // 5. Sequence & CoreGeneration guards on TryConfirmApplied and TryRecordFailure
        var (latestDesired, latestVer) = tracker.SyncDesired(desiredAfterLive);
        var ticketOldSeq = tracker.CreateTicket(stampedV10, null, targetCoreGen: 2);
        var ticketNewGen2 = tracker.CreateTicket(latestDesired, null, targetCoreGen: 2);
        Assert.True(ticketNewGen2.RequestSeq > ticketOldSeq.RequestSeq);

        Assert.True(tracker.TryConfirmApplied(ticketNewGen2, currentCoreGen: 2, latestDesired, isEn: true, out var stGen2, out var matchedGen2));
        Assert.True(matchedGen2);
        Assert.Equal(RuntimeConsistencyState.Synced, stGen2.State);
        Assert.Equal(latestVer, stGen2.AppliedVersion);
        Assert.False(stGen2.HasUnappliedChanges);

        // Late older RequestSeq success AND failure are rejected
        Assert.False(tracker.TryConfirmApplied(ticketOldSeq, currentCoreGen: 2, latestDesired, isEn: true, out _, out _));
        Assert.False(tracker.TryRecordFailure(ticketOldSeq.RequestSeq, 2, 2, true, true, "stale seq fail", latestDesired, true));
        Assert.Equal(RuntimeConsistencyState.Synced, tracker.State);

        // Pre-restart TargetCoreGeneration (G1 when current is G2) is rejected EVEN with a higher RequestSeq!
        var ticketPreRestartHigherSeq = tracker.CreateTicket(stampedV10, null, targetCoreGen: 1);
        Assert.True(ticketPreRestartHigherSeq.RequestSeq > ticketNewGen2.RequestSeq);
        Assert.False(tracker.TryConfirmApplied(ticketPreRestartHigherSeq, currentCoreGen: 2, latestDesired, isEn: true, out _, out _));
        Assert.False(tracker.TryRecordFailure(ticketPreRestartHigherSeq.RequestSeq, 1, 2, true, true, "pre-restart fail", latestDesired, true));
        Assert.Equal(RuntimeConsistencyState.Synced, tracker.State);
        Assert.Equal("prof-b", tracker.AppliedProfileId);

        // Clean live patch when synced converges to Synced and advances AppliedVersion == DesiredVersion
        var syncedLiveDesired = latestDesired.WithMutatedFields(mutateSettings: s => { s.ClashMode = "rule"; return s; });
        Assert.True(tracker.TryConfirmLivePatch(
            expectedCoreGen: 2, currentCoreGen: 2,
            mutateSingleField: s => s.WithMutatedFields(mutateSettings: cfg => { cfg.ClashMode = "rule"; return cfg; }),
            syncedLiveDesired, isEn: true, out var stSyncedLive));
        Assert.Equal(RuntimeConsistencyState.Synced, stSyncedLive.State);
        Assert.Equal(stSyncedLive.DesiredVersion, stSyncedLive.AppliedVersion);
        Assert.False(stSyncedLive.HasUnappliedChanges);

        // 6. ClearApplied resets applied fields without resetting DesiredConfigVersion or LastConfirmedApplySeq monotonicity
        var desBeforeClear = tracker.DesiredConfigVersion;
        var seqBeforeClear = tracker.LastConfirmedApplySeq;
        tracker.ClearApplied();
        Assert.Null(tracker.AppliedSnapshot);
        Assert.Equal(0L, tracker.AppliedConfigVersion);
        Assert.Null(tracker.AppliedProfileId);
        Assert.Equal(desBeforeClear, tracker.DesiredConfigVersion);
        Assert.Equal(seqBeforeClear, tracker.LastConfirmedApplySeq);
    }

    [Fact]
    public async Task R3_AsyncBarrier_V10V11Interleaving_AndCandidateApplyPaths_CatchConcurrentWritesAsSavedNotApplied()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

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
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var dir = Path.Combine(_tempDir, "r3-async-barrier-interleaving");
        try
        {
            using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-r3-barrier"));
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
            var subA = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "r3-sub-a",
                Name = "Sub A",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "A-Node-1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);
            var subB = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "r3-sub-b",
                Name = "Sub B",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "B-Node-1", Type = "socks5", Server = "127.0.0.1", Port = 1082 }]
            }, makeActiveIfNone: false);

            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);

            // 1. Deterministic async-barrier v10/v11 interleaving via BeforeConfirmAppliedHookForTest
            ctrl.Store.ApplyQuickLocalRule("domain_suffix", "v10-barrier.example", "direct", isEn: true);
            var v10 = ctrl.DesiredConfigVersion;

            var v10Paused = new TaskCompletionSource<ConfigApplyTicket>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseV10 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.BeforeConfirmAppliedHookForTest = async (ticket, ct) =>
            {
                v10Paused.TrySetResult(ticket);
                await releaseV10.Task.WaitAsync(ct);
            };

            var applyV10Task = ctrl.RestartCoreIfRunningAsync(serverCts.Token);
            var pausedTicket = await v10Paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(v10, pausedTicket.InputSnapshot.SourceDesiredVersion);

            // Mutate Store to v11 while v10 is paused right before confirmation
            ctrl.Store.ApplyQuickLocalRule("domain_suffix", "v11-barrier.example", "reject", isEn: true);
            var v11 = ctrl.DesiredConfigVersion;
            Assert.Equal(v10 + 1, v11);

            releaseV10.TrySetResult();
            await applyV10Task;
            ctrl.BeforeConfirmAppliedHookForTest = null;

            Assert.Equal(v10, ctrl.AppliedConfigVersion);
            Assert.Equal(v11, ctrl.DesiredConfigVersion);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);

            // Both sync atomic snapshot and async status report identical coherent state
            var syncSnap = ctrl.CaptureRuntimeStatusSnapshotSync();
            var asyncSnap = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("saved-not-applied", syncSnap.ConfigApplyState);
            Assert.Equal(v10, syncSnap.AppliedConfigVersion);
            Assert.Equal(v11, syncSnap.DesiredConfigVersion);
            Assert.True(syncSnap.HasUnappliedChanges);
            Assert.Equal(syncSnap.ConfigApplyState, asyncSnap.ConfigApplyState);
            Assert.Equal(syncSnap.AppliedConfigVersion, asyncSnap.AppliedConfigVersion);
            Assert.Equal(syncSnap.DesiredConfigVersion, asyncSnap.DesiredConfigVersion);

            // UI-only mutation during v11 retry barrier MUST NOT falsely trigger SavedNotApplied
            var uiPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseUi = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.BeforeConfirmAppliedHookForTest = async (_, ct) =>
            {
                uiPaused.TrySetResult();
                await releaseUi.Task.WaitAsync(ct);
            };
            var retryV11Task = ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            await uiPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ctrl.Store.UpdateSettings(s => { s.Theme = "dark"; s.Notifications = false; s.AutoLaunch = true; s.SilentStart = true; });
            releaseUi.TrySetResult();
            await retryV11Task;
            ctrl.BeforeConfirmAppliedHookForTest = null;
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.Equal(v11, ctrl.AppliedConfigVersion);
            Assert.Equal(v11, ctrl.DesiredConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);

            // 2. Candidate path A: ActivateSubscriptionAsync(subB) paused mid-reload while concurrent local rule commits
            var actEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAct = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.HotReloadTestHook = async (_, _, _, ct) =>
            {
                actEntered.TrySetResult();
                await releaseAct.Task.WaitAsync(ct);
                return true;
            };
            var actTask = ctrl.ActivateSubscriptionAsync(subB.Id, serverCts.Token);
            await actEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ctrl.Store.ApplyQuickLocalRule("domain_suffix", "concurrent-activate.example", "direct", isEn: true);
            releaseAct.TrySetResult();
            await actTask;
            ctrl.HotReloadTestHook = null;

            Assert.Equal(subB.Id, ctrl.Store.ActiveSubId);
            Assert.Equal(subB.Id, ctrl.AppliedProfileId);
            Assert.Equal(subB.ConfigHash, ctrl.AppliedConfigHash);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.True(ctrl.AppliedConfigVersion < ctrl.DesiredConfigVersion);

            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.False(ctrl.HasUnappliedChanges);

            // 3. Candidate path B: SaveRawSubscriptionContentAsync paused mid-reload while concurrent custom node commits
            const string editedYaml = """
                proxies:
                  - name: B-Node-Edited
                    type: socks5
                    server: 127.0.0.1
                    port: 1083
                """;
            var rawEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRaw = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.HotReloadTestHook = async (_, _, _, ct) =>
            {
                rawEntered.TrySetResult();
                await releaseRaw.Task.WaitAsync(ct);
                return true;
            };
            var rawTask = ctrl.SaveRawSubscriptionContentAsync(subB.Id, editedYaml, serverCts.Token);
            await rawEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ctrl.Store.SaveCustomNode(new CustomNodeRecord
            {
                Id = "concurrent-raw-custom",
                Enabled = true,
                Node = new ProxyNode { Name = "Custom-During-Raw", Type = "socks5", Server = "127.0.0.1", Port = 1099 }
            });
            releaseRaw.TrySetResult();
            var savedRaw = await rawTask;
            ctrl.HotReloadTestHook = null;

            Assert.Equal(subB.Id, ctrl.AppliedProfileId);
            Assert.Equal(savedRaw.ConfigHash, ctrl.AppliedConfigHash);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.True(ctrl.AppliedConfigVersion < ctrl.DesiredConfigVersion);

            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.False(ctrl.HasUnappliedChanges);

            // 4. Candidate path C: SetClashModeAsync("block") paused mid-reload while concurrent local rule commits
            var blockEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBlock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.HotReloadTestHook = async (_, _, _, ct) =>
            {
                blockEntered.TrySetResult();
                await releaseBlock.Task.WaitAsync(ct);
                return true;
            };
            var blockTask = ctrl.SetClashModeAsync("block", serverCts.Token);
            await blockEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ctrl.Store.ApplyQuickLocalRule("domain_suffix", "concurrent-block.example", "reject", isEn: true);
            releaseBlock.TrySetResult();
            await blockTask;
            ctrl.HotReloadTestHook = null;

            Assert.Equal("block", ctrl.Store.CurrentClashMode);
            Assert.Equal("block", ctrl.AppliedClashMode);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.True(ctrl.AppliedConfigVersion < ctrl.DesiredConfigVersion);

            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);
            Assert.Equal(subA.Id, ctrl.Store.ListSubscriptions().First(s => s.Id == subA.Id).Id);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task R3_LaneSerializationVsStoreInterleaving_PreRestartGenerationGuard_AndOutOfOrderRejection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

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
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var dir = Path.Combine(_tempDir, "r3-lane-vs-store-and-gen-guard");
        try
        {
            using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-r3-lane"));
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
            var subA = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "lane-sub-a",
                Name = "Lane A",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Lane-A-1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);
            var subB = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "lane-sub-b",
                Name = "Lane B",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Lane-B-1", Type = "socks5", Server = "127.0.0.1", Port = 1082 }]
            }, makeActiveIfNone: false);
            var subC = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "lane-sub-c",
                Name = "Lane C",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Lane-C-1", Type = "socks5", Server = "127.0.0.1", Port = 1083 }]
            }, makeActiveIfNone: false);

            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);

            // 1. Serialization/superseding proof on CoreLifecycleLane: Activate(subC) supersedes in-flight Activate(subB)
            var activeReloads = 0;
            var maxConcurrentReloads = 0;
            var subBEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var subBCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.HotReloadTestHook = async (prof, _, _, ct) =>
            {
                var cur = Interlocked.Increment(ref activeReloads);
                int prevMax;
                do { prevMax = Volatile.Read(ref maxConcurrentReloads); }
                while (cur > prevMax && Interlocked.CompareExchange(ref maxConcurrentReloads, cur, prevMax) != prevMax);
                try
                {
                    if (prof.Id == subB.Id)
                    {
                        subBEntered.TrySetResult();
                        try { await Task.Delay(Timeout.Infinite, ct); }
                        catch (OperationCanceledException)
                        {
                            subBCancelled.TrySetResult();
                            throw;
                        }
                    }
                    return true;
                }
                finally { Interlocked.Decrement(ref activeReloads); }
            };

            var activateBTask = ctrl.ActivateSubscriptionAsync(subB.Id, serverCts.Token);
            await subBEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var activateCTask = ctrl.ActivateSubscriptionAsync(subC.Id, serverCts.Token);

            await subBCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var bEx = await Assert.ThrowsAnyAsync<Exception>(() => activateBTask);
            Assert.True(bEx is OperationSupersededException or OperationCanceledException, $"Unexpected exception: {bEx}");
            await activateCTask;
            ctrl.HotReloadTestHook = null;

            Assert.Equal(1, Volatile.Read(ref maxConcurrentReloads));
            Assert.Equal(subC.Id, ctrl.Store.ActiveSubId);
            Assert.Equal(subC.Id, ctrl.AppliedProfileId);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);

            // 2. Interleaving proof: save-first Store write does NOT block on CoreLifecycleLane and is caught as SavedNotApplied
            var reloadPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.HotReloadTestHook = async (_, _, _, ct) =>
            {
                reloadPaused.TrySetResult();
                await releaseReload.Task.WaitAsync(ct);
                return true;
            };
            var reloadTask = ctrl.RestartCoreIfRunningAsync(serverCts.Token);
            await reloadPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var savedInterleaved = ctrl.Store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "interleaved-rule",
                Name = "Interleaved",
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = "direct",
                Values = ["interleaved.example"],
                Enabled = true
            });
            Assert.NotNull(savedInterleaved);
            releaseReload.TrySetResult();
            await reloadTask;
            ctrl.HotReloadTestHook = null;

            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.True(ctrl.AppliedConfigVersion < ctrl.DesiredConfigVersion);

            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);

            // 3. Pre-restart CoreGeneration guard: callback captured on G1 CANNOT overwrite G2 after restart
            ctrl.Store.ApplyQuickLocalRule("domain_suffix", "gen1-pending.example", "direct", isEn: true);
            var gen1 = ctrl.CurrentCoreGeneration;
            var g1BarrierHit = new TaskCompletionSource<ConfigApplyTicket>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseG1Barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.BeforeConfirmAppliedHookForTest = async (ticket, ct) =>
            {
                g1BarrierHit.TrySetResult(ticket);
                await releaseG1Barrier.Task.WaitAsync(ct);
            };

            var g1ReloadTask = ctrl.RestartCoreIfRunningAsync(serverCts.Token);
            var g1Ticket = await g1BarrierHit.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(gen1, g1Ticket.TargetCoreGeneration);

            // Simulate kernel restart into G2 (new rule + new core generation G2 confirmed Synced)
            ctrl.Store.ApplyQuickLocalRule("domain_suffix", "gen2-confirmed.example", "proxy", isEn: true);
            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);
            var gen2 = ctrl.CurrentCoreGeneration;
            var g2AppliedVer = ctrl.AppliedConfigVersion;
            Assert.True(gen2 > gen1);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.Equal(ctrl.DesiredConfigVersion, g2AppliedVer);

            // Release late G1 confirmation -> rejected by CoreGeneration guard, G2 stays Synced!
            releaseG1Barrier.TrySetResult();
            await g1ReloadTask;
            ctrl.BeforeConfirmAppliedHookForTest = null;

            Assert.Equal(gen2, ctrl.CurrentCoreGeneration);
            Assert.Equal(g2AppliedVer, ctrl.AppliedConfigVersion);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.False(ctrl.HasUnappliedChanges);

            // Explicit G1 ticket & G1 failure & out-of-order seq rejection
            var (curSnap, _) = ctrl.ApplyTracker.SyncDesired(ctrl.CaptureCurrentDesiredSnapshot());
            var staleGen1Ticket = ctrl.ApplyTracker.CreateTicket(curSnap, ctrl.GetEffectiveActiveProfile(), gen1);
            Assert.False(ctrl.ApplyTracker.TryConfirmApplied(
                staleGen1Ticket, ctrl.CurrentCoreGeneration, ctrl.CaptureCurrentDesiredSnapshot(), isEn: true, out _, out _));
            Assert.False(ctrl.ApplyTracker.TryRecordFailure(
                staleGen1Ticket.RequestSeq, gen1, ctrl.CurrentCoreGeneration, ctrl.Runtime.IsCoreRunning,
                isUnknown: true, "late G1 fail", ctrl.CaptureCurrentDesiredSnapshot(), isEn: true));
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.Null(ctrl.LastConfigApplyMessage);
            Assert.Equal(subA.Id, ctrl.Store.ListSubscriptions().First(s => s.Id == subA.Id).Id);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task R3_LivePatchIsolation_AndAllSixPaths_ModeNodeRuleReloadSwitchAndRollback()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var failAllReloads = 0;
        var failNextReloadOnce = 0;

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
                                if (Volatile.Read(ref failAllReloads) == 1
                                    || Interlocked.Exchange(ref failNextReloadOnce, 0) == 1)
                                {
                                    await WriteHttpJsonResponseAsync(
                                        client, stream, 500, "Internal Server Error", """{"message":"mock-500"}""", serverCts.Token);
                                    return;
                                }
                            }
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var dir = Path.Combine(_tempDir, "r3-live-patch-and-six-paths");
        try
        {
            using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-r3-6paths"));
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; s.ClashMode = "rule"; });
            var subA = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "six-sub-a",
                Name = "Six A",
                Format = "clash",
                Nodes =
                [
                    new ProxyNode { Name = "Node-A", Type = "socks5", Server = "127.0.0.1", Port = 1081 },
                    new ProxyNode { Name = "Node-B", Type = "socks5", Server = "127.0.0.1", Port = 1082 }
                ]
            }, makeActiveIfNone: true);
            var subB = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "six-sub-b",
                Name = "Six B",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Node-B1", Type = "socks5", Server = "127.0.0.1", Port = 1083 }]
            }, makeActiveIfNone: false);

            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            var appliedBase = ctrl.AppliedConfigVersion;

            // Path 1 (Rule edit failed reload -> SavedNotApplied)
            Volatile.Write(ref failAllReloads, 1);
            await ctrl.AddQuickLocalRuleAsync("domain_suffix", "pending-rule.example", "direct", serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.Equal(appliedBase, ctrl.AppliedConfigVersion);
            Assert.True(ctrl.DesiredConfigVersion > appliedBase);

            // Path 2 (Live mode switch MUST NOT confirm the unapplied local rule!)
            await ctrl.SetClashModeAsync("global", serverCts.Token);
            Assert.Equal("global", ctrl.Store.CurrentClashMode);
            Assert.Equal("global", ctrl.AppliedClashMode);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.Equal(appliedBase, ctrl.AppliedConfigVersion);
            Assert.True(ctrl.DesiredConfigVersion > appliedBase);

            // Path 3 (Live node switch MUST NOT confirm the unapplied local rule!)
            await ctrl.SelectNodeAsync("Node-B", serverCts.Token);
            Assert.Equal("Node-B", ctrl.Store.SelectedNode);
            Assert.Equal("Node-B", ctrl.AppliedSelectedNode);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.Equal(appliedBase, ctrl.AppliedConfigVersion);
            Assert.True(ctrl.DesiredConfigVersion > appliedBase);

            // Live log-level patch also stays isolated from the unapplied local rule
            await ctrl.SetLogLevelAsync("debug", serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.Equal(appliedBase, ctrl.AppliedConfigVersion);

            // Path 4 (Full reload reconciles all pending edits cleanly to Synced)
            Volatile.Write(ref failAllReloads, 0);
            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.False(ctrl.HasUnappliedChanges);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.Equal("global", ctrl.AppliedClashMode);
            Assert.Equal("Node-B", ctrl.AppliedSelectedNode);

            // Live mode & node switches when already Synced advance AppliedConfigVersion == DesiredConfigVersion
            await ctrl.SetClashModeAsync("rule", serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);

            await ctrl.SelectNodeAsync("Node-A", serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);

            // Path 5 (Subscription switch clean + rollback on failed reload)
            await ctrl.ActivateSubscriptionAsync(subB.Id, serverCts.Token);
            Assert.Equal(subB.Id, ctrl.Store.ActiveSubId);
            Assert.Equal(subB.Id, ctrl.AppliedProfileId);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);

            Volatile.Write(ref failNextReloadOnce, 1);
            await Assert.ThrowsAnyAsync<Exception>(() => ctrl.ActivateSubscriptionAsync(subA.Id, serverCts.Token));
            Assert.Equal(subB.Id, ctrl.Store.ActiveSubId);
            Assert.Equal(subB.Id, ctrl.AppliedProfileId);
            Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConfigApplyState);
            Assert.False(ctrl.HasUnappliedChanges);

            // Path 6 (SaveLocalRuleAsync rollback on failed reload restores Store & kernel coherently)
            Volatile.Write(ref failNextReloadOnce, 1);
            await Assert.ThrowsAnyAsync<Exception>(() => ctrl.SaveLocalRuleAsync(new LocalRuleRecord
            {
                Id = "rollback-local-rule",
                Name = "Rollback Rule",
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = "reject",
                Values = ["should-rollback.example"],
                Enabled = true
            }, serverCts.Token));
            Assert.DoesNotContain(ctrl.Store.ListLocalRules(), static r => r.Id == "rollback-local-rule");
            Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConfigApplyState);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    private sealed class Wave2NoopProxyBackend : ISystemProxyBackend
    {
        public ProxyRegistrySnapshot ReadSnapshot() => new();
        public void ApplyProxy(string server, string bypass) { }
        public void RestoreSnapshot(ProxyRegistrySnapshot snapshot) { }
        public void DisableIfServerMatches(string server) { }
    }

    private sealed record Wave2CommittedState(
        bool CustomEnabled,
        string CustomNodeName,
        string LocalDomain,
        string CrsTarget,
        string CrsDomain);

    [Fact]
    public async Task Issue23_EndToEnd_BuildPreparedConfig_And_DesiredSnapshot_RemainVersionConsistentUnderContinuousWritesAndRollback()
    {
        var dir = Path.Combine(_tempDir, "issue23-e2e-concurrency");
        var noBin = Path.Combine(_tempDir, "issue23-no-bin");
        Directory.CreateDirectory(noBin);
        using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new Wave2NoopProxyBackend());
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "en";
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.UseBuiltinRules = false;
            s.BlockQuic = false;
        });
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "i23-sub",
            Name = "Issue23 Base",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Base-Node", Type = "socks5", Server = "127.0.0.1", Port = 1081 }],
            Raw = "proxies:\n  - { name: Base-Node, type: socks5, server: 127.0.0.1, port: 1081 }\n"
        }, makeActiveIfNone: true);

        var stateGate = new Lock();
        var byVersions = new Dictionary<(long CustomVer, long LocalRev, long CrsRev), Wave2CommittedState>();

        void RecordCurrentState(bool customEnabled, string customName, string localDomain, string crsTarget, string crsDomain)
        {
            var stamp = ctrl.Store.GetStateVersionStamp();
            var localRev = ctrl.Store.LocalRulesRevision;
            var crsMeta = Assert.Single(ctrl.Store.ListCustomRuleSets(), static c => c.Id == "i23-crs");
            lock (stateGate)
            {
                byVersions[(stamp.CustomNodesVersion, localRev, crsMeta.ContentRevision)] =
                    new(customEnabled, customName, localDomain, crsTarget, crsDomain);
            }
        }

        // Seed v0 across custom node, local rule, and enabled custom rule-set
        ctrl.Store.SaveCustomNode(new CustomNodeRecord
        {
            Id = "i23-cn",
            Enabled = true,
            Node = new ProxyNode { Name = "CN-Step-0", Type = "socks5", Server = "127.0.0.1", Port = 2000 }
        });
        ctrl.Store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "i23-lr",
            Name = "I23 Local",
            Mode = "structured",
            MatchType = "domain_suffix",
            Target = "direct",
            Values = ["lr-step-0.example"],
            Enabled = true
        });
        ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "i23-crs",
            Name = "I23 CRS",
            Url = "https://rules.example/i23.list",
            Target = "direct",
            Enabled = true,
            Rules = ["DOMAIN-SUFFIX,crs-step-0.example,DIRECT"]
        });
        RecordCurrentState(true, "CN-Step-0", "lr-step-0.example", "direct", "crs-step-0.example");

        // Part 1: Deterministic sync-point proof — concurrent mutations landing AFTER AppStore lock release
        // (before payload hydration and during YAML building) MUST NOT tear the snapshot's YAML vs InputSnapshot!
        var hookFired = 0;
        var postSnapLocalRev = 0L;
        ctrl.Store.AfterSnapshotLockBeforeHydrateHookForTest = () =>
        {
            if (Interlocked.Exchange(ref hookFired, 1) != 0) return;
            ctrl.Store.SaveCustomNode(new CustomNodeRecord
            {
                Id = "i23-cn",
                Enabled = false,
                Node = new ProxyNode { Name = "CN-AfterLock", Type = "socks5", Server = "127.0.0.1", Port = 2001 }
            });
            ctrl.Store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "i23-lr",
                Name = "I23 Local",
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = "reject",
                Values = ["lr-after-lock.example"],
                Enabled = true
            });
            ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "i23-crs",
                Name = "I23 CRS",
                Url = "https://rules.example/i23.list",
                Target = "reject",
                Enabled = true,
                Rules = ["DOMAIN-SUFFIX,crs-after-lock.example,REJECT"]
            });
            postSnapLocalRev = ctrl.Store.LocalRulesRevision;
            RecordCurrentState(false, "CN-AfterLock", "lr-after-lock.example", "reject", "crs-after-lock.example");
        };

        var (_, detBuilt, detSnap) = await ctrl.BuildPreparedCandidateConfigAsync(null);
        ctrl.Store.AfterSnapshotLockBeforeHydrateHookForTest = null;

        Assert.Equal(1, Volatile.Read(ref hookFired));
        // Built YAML and detSnap MUST reflect the pre-mutation atomic v0 snapshot (zero tear!)
        Assert.Contains("CN-Step-0", detBuilt.Yaml);
        Assert.DoesNotContain("CN-AfterLock", detBuilt.Yaml);
        Assert.Contains("lr-step-0.example", detBuilt.Yaml);
        Assert.DoesNotContain("lr-after-lock.example", detBuilt.Yaml);
        Assert.Contains("crs-step-0.example", detBuilt.Yaml);
        Assert.DoesNotContain("crs-after-lock.example", detBuilt.Yaml);
        Assert.True(detSnap.LocalRulesRevision < postSnapLocalRev);
        // Because newer state landed during build, detSnap is stamped strictly behind DesiredConfigVersion
        Assert.True(detSnap.SourceDesiredVersion < ctrl.DesiredConfigVersion);

        // Confirming detSnap against mock running core marks SavedNotApplied (never falsely Synced!)
        ctrl.AttachMockRunningCoreForTest(apiPort: 29451, initTopology: true);
        var staleTicket = new ConfigApplyTicket(
            ctrl.ApplyTracker.NextRequestSeq() + 100, ctrl.CurrentCoreGeneration, detSnap, null);
        Assert.True(ctrl.ApplyTracker.TryConfirmApplied(
            staleTicket, ctrl.CurrentCoreGeneration, ctrl.CaptureCurrentDesiredSnapshot(), isEn: true, out _, out _));
        Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
        Assert.True(ctrl.HasUnappliedChanges);

        // Part 2: Continuous concurrent writes (custom node toggle + local rule + rule-set + injected save failures/rollbacks)
        // alongside continuous BuildPreparedCandidateConfigAsync, BuildCurrentConfigInternalAsync, and CaptureCurrentDesiredSnapshot
        var writerDone = 0;
        var committedSteps = 0;
        var rolledBackFaults = 0;
        var buildChecks = 0;
        var desiredChecks = 0;
        var currentConfigChecks = 0;
        var failures = new List<string>();
        var failNextPersist = 0;

        ctrl.Store.BeforePersistIndexHookForTest = () =>
        {
            if (Interlocked.Exchange(ref failNextPersist, 0) == 1)
                throw new IOException("Simulated concurrent persist fault");
        };

        var writerTask = Task.Factory.StartNew(() =>
        {
            var curEnabled = false;
            var curCnName = "CN-AfterLock";
            var curLrDomain = "lr-after-lock.example";
            var curCrsTarget = "reject";
            var curCrsDomain = "crs-after-lock.example";

            for (var step = 1; step <= 24; step++)
            {
                if (step % 4 == 0)
                {
                    var stampBefore = ctrl.Store.GetStateVersionStamp();
                    var desiredBefore = ctrl.DesiredConfigVersion;
                    var snapBefore = ctrl.CaptureCurrentDesiredSnapshot();
                    Interlocked.Exchange(ref failNextPersist, 1);
                    try
                    {
                        ctrl.Store.SaveLocalRule(new LocalRuleRecord
                        {
                            Id = "i23-lr",
                            Name = "Should Rollback",
                            Mode = "structured",
                            MatchType = "domain_suffix",
                            Target = "direct",
                            Values = [$"failed-rollback-{step}.example"],
                            Enabled = true
                        });
                        lock (failures) failures.Add($"Expected IOException on fault step {step}");
                    }
                    catch (IOException)
                    {
                        Interlocked.Increment(ref rolledBackFaults);
                        if (ctrl.Store.GetStateVersionStamp() != stampBefore)
                            lock (failures) failures.Add($"Stamp mutated on rolled-back write at step {step}");
                        if (ctrl.DesiredConfigVersion != desiredBefore)
                            lock (failures) failures.Add($"DesiredConfigVersion mutated on rolled-back write at step {step}");
                        if (ctrl.CaptureCurrentDesiredSnapshot().Fingerprint != snapBefore.Fingerprint)
                            lock (failures) failures.Add($"Desired snapshot changed on rolled-back write at step {step}");
                    }
                    continue;
                }

                switch (step % 3)
                {
                    case 0:
                        curEnabled = !curEnabled;
                        curCnName = $"CN-Step-{step}";
                        ctrl.Store.SaveCustomNode(new CustomNodeRecord
                        {
                            Id = "i23-cn",
                            Enabled = curEnabled,
                            Node = new ProxyNode { Name = curCnName, Type = "socks5", Server = "127.0.0.1", Port = 2100 + step }
                        });
                        break;
                    case 1:
                        curLrDomain = $"lr-step-{step}.example";
                        ctrl.Store.SaveLocalRule(new LocalRuleRecord
                        {
                            Id = "i23-lr",
                            Name = "I23 Local",
                            Mode = "structured",
                            MatchType = "domain_suffix",
                            Target = step % 2 == 0 ? "direct" : "reject",
                            Values = [curLrDomain],
                            Enabled = true
                        });
                        break;
                    default:
                        curCrsTarget = step % 2 == 0 ? "direct" : "reject";
                        curCrsDomain = $"crs-step-{step}.example";
                        var ruleTarget = curCrsTarget == "direct" ? "DIRECT" : "REJECT";
                        ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
                        {
                            Id = "i23-crs",
                            Name = "I23 CRS",
                            Url = "https://rules.example/i23.list",
                            Target = curCrsTarget,
                            Enabled = true,
                            Rules = [$"DOMAIN-SUFFIX,{curCrsDomain},{ruleTarget}"]
                        });
                        break;
                }
                RecordCurrentState(curEnabled, curCnName, curLrDomain, curCrsTarget, curCrsDomain);
                Interlocked.Increment(ref committedSteps);
            }
            Volatile.Write(ref writerDone, 1);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var builderReader = Task.Factory.StartNew(async () =>
        {
            while (Volatile.Read(ref writerDone) == 0 || Volatile.Read(ref buildChecks) < 12)
            {
                var (_, built, snap) = await ctrl.BuildPreparedCandidateConfigAsync(null);
                var crsStamp = Assert.Single(snap.EnabledRuleSets, static c => c.Id == "i23-crs");
                Wave2CommittedState? expected;
                lock (stateGate)
                    byVersions.TryGetValue((snap.CustomNodesVersion, snap.LocalRulesRevision, crsStamp.ContentRevision), out expected);
                if (expected != null)
                {
                    if (expected.CustomEnabled && !built.Yaml.Contains(expected.CustomNodeName, StringComparison.Ordinal))
                        lock (failures) failures.Add($"Missing enabled custom node {expected.CustomNodeName} for v={snap.CustomNodesVersion}");
                    if (!expected.CustomEnabled && built.Yaml.Contains("CN-Step-", StringComparison.Ordinal))
                        lock (failures) failures.Add($"Disabled custom node leaked into YAML for v={snap.CustomNodesVersion}");
                    if (!built.Yaml.Contains(expected.LocalDomain, StringComparison.Ordinal))
                        lock (failures) failures.Add($"Local rule mismatch: expected {expected.LocalDomain} for rev={snap.LocalRulesRevision}");
                    if (!built.Yaml.Contains(expected.CrsDomain, StringComparison.Ordinal))
                        lock (failures) failures.Add($"CRS rule mismatch: expected {expected.CrsDomain} for rev={crsStamp.ContentRevision}");
                    if (!string.Equals(crsStamp.Target, expected.CrsTarget, StringComparison.Ordinal))
                        lock (failures) failures.Add($"CRS target mismatch: expected {expected.CrsTarget}, got {crsStamp.Target}");
                }
                Assert.DoesNotContain("failed-rollback-", built.Yaml);
                Interlocked.Increment(ref buildChecks);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        var desiredAndCurrentReader = Task.Factory.StartNew(async () =>
        {
            while (Volatile.Read(ref writerDone) == 0 || Volatile.Read(ref desiredChecks) < 30)
            {
                var dSnap = ctrl.CaptureCurrentDesiredSnapshot();
                Assert.Equal("i23-sub", dSnap.EffectiveProfileId);
                Assert.Single(dSnap.EnabledRuleSets);
                Interlocked.Increment(ref desiredChecks);

                if (Volatile.Read(ref desiredChecks) % 5 == 0)
                {
                    var (_, curBuilt) = await ctrl.BuildCurrentConfigInternalAsync();
                    Assert.DoesNotContain("failed-rollback-", curBuilt.Yaml);
                    Assert.Contains("Base-Node", curBuilt.Yaml);
                    Interlocked.Increment(ref currentConfigChecks);
                }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        await Task.WhenAll(writerTask, builderReader, desiredAndCurrentReader).WaitAsync(TimeSpan.FromSeconds(30));
        ctrl.Store.BeforePersistIndexHookForTest = null;

        Assert.Empty(failures);
        Assert.Equal(18, committedSteps);
        Assert.Equal(6, rolledBackFaults);
        Assert.True(buildChecks >= 12);
        Assert.True(desiredChecks >= 30);
        Assert.True(currentConfigChecks >= 4);
        Assert.Equal(ctrl.CaptureCurrentDesiredSnapshotUncached().Fingerprint, ctrl.CaptureCurrentDesiredSnapshot().Fingerprint);
    }

    [Fact]
    public async Task DesiredSnapshotCache_StoreStateStampKey_InvalidatesImmediatelyOnEveryAppStoreMutationPath()
    {
        var dir = Path.Combine(_tempDir, "desired-cache-exhaustive");
        var noBin = Path.Combine(_tempDir, "desired-cache-no-bin");
        Directory.CreateDirectory(noBin);
        using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new Wave2NoopProxyBackend());
        ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });

        var sub1 = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "cache-sub-1",
            Name = "Cache Sub 1",
            Url = "https://sub1.example/clash.yaml",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "S1-Node-A", Type = "socks5", Server = "127.0.0.1", Port = 3001 }],
            Raw = "proxies:\n  - { name: S1-Node-A, type: socks5, server: 127.0.0.1, port: 3001 }\n"
        }, makeActiveIfNone: true);
        var sub2 = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "cache-sub-2",
            Name = "Cache Sub 2",
            Url = "https://sub2.example/clash.yaml",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "S2-Node-A", Type = "socks5", Server = "127.0.0.1", Port = 3002 }],
            Raw = "proxies:\n  - { name: S2-Node-A, type: socks5, server: 127.0.0.1, port: 3002 }\n"
        }, makeActiveIfNone: false);

        // Cache hit identity on unchanged store + isolation from returned CoreRuntimeStatus.NodeOverride mutation
        ctrl.Store.SetNodeOverride(new ManagedNodeOverride { ProfileId = sub1.Id, Group = AppConstants.SmartGroup, Name = "S1-Node-A" });
        var hit1 = ctrl.CaptureCurrentDesiredSnapshot();
        var hit2 = ctrl.CaptureCurrentDesiredSnapshot();
        var uncached0 = ctrl.CaptureCurrentDesiredSnapshotUncached();
        Assert.Same(hit1, hit2);
        Assert.Equal(uncached0.Fingerprint, hit1.Fingerprint);
        var rtStatus = ctrl.CaptureRuntimeStatusSnapshotSync();
        Assert.NotNull(rtStatus.NodeOverride);
        rtStatus.NodeOverride!.Name = "TAMPERED";
        Assert.Equal("S1-Node-A", ctrl.CaptureCurrentDesiredSnapshot().NodeOverride!.Name);

        void AssertInvalidates(string label, Action mutate, bool expectFingerprintAdvance = true)
        {
            var beforeSnap = ctrl.CaptureCurrentDesiredSnapshot();
            var beforeStamp = ctrl.Store.GetStateVersionStamp();
            var beforeVer = ctrl.DesiredConfigVersion;
            Assert.Same(beforeSnap, ctrl.CaptureCurrentDesiredSnapshot());

            mutate();

            var afterStamp = ctrl.Store.GetStateVersionStamp();
            var afterSnap = ctrl.CaptureCurrentDesiredSnapshot();
            var afterUncached = ctrl.CaptureCurrentDesiredSnapshotUncached();
            var afterVer = ctrl.DesiredConfigVersion;

            Assert.True(afterStamp != beforeStamp, $"{label}: StoreStateStamp did not advance");
            Assert.False(ReferenceEquals(beforeSnap, afterSnap), $"{label}: cached ConfigInputSnapshot was not invalidated");
            Assert.Equal(afterUncached.Fingerprint, afterSnap.Fingerprint);
            Assert.Same(afterSnap, ctrl.CaptureCurrentDesiredSnapshot());
            if (expectFingerprintAdvance)
            {
                Assert.NotEqual(beforeSnap.Fingerprint, afterSnap.Fingerprint);
                Assert.Equal(beforeVer + 1, afterVer);
            }
        }

        // 1. UpdateSettings (settings mutation)
        AssertInvalidates("UpdateSettings(MixedPort)", () => ctrl.Store.UpdateSettings(s => s.MixedPort = 7895));
        AssertInvalidates("UpdateSettings(DnsRemote)", () => ctrl.Store.UpdateSettings(s => s.DnsRemote = "1.1.1.1"));

        // 2. ActiveSubId setter & CommitProfileActivation
        AssertInvalidates("ActiveSubId setter", () => ctrl.Store.ActiveSubId = sub2.Id);
        AssertInvalidates("CommitProfileActivation", () => ctrl.Store.CommitProfileActivation(sub1.Id));

        // 3. SaveSubscription (content change on active sub)
        AssertInvalidates("SaveSubscription", () => ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = sub1.Id,
            Name = "Cache Sub 1 Updated",
            Url = sub1.Url,
            Format = "clash",
            Nodes = [new ProxyNode { Name = "S1-Node-B", Type = "socks5", Server = "127.0.0.1", Port = 3011 }],
            Raw = "proxies:\n  - { name: S1-Node-B, type: socks5, server: 127.0.0.1, port: 3011 }\n"
        }));

        // 4. SetSubscriptionFallbackNodes
        AssertInvalidates("SetSubscriptionFallbackNodes", () =>
            ctrl.Store.SetSubscriptionFallbackNodes(sub1.Id, [new FallbackNodeEntry { Name = "S1-Node-B", Fingerprint = "fp-b" }]));

        // 5. TryCommitSubscriptionRefresh (ticket overload)
        Assert.True(ctrl.Store.TryBeginSubscriptionRefresh(sub1.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out var subTicket));
        const string refYaml1 = "proxies:\n  - { name: S1-Refresh-1, type: socks5, server: 127.0.0.1, port: 3012 }\n";
        var parsedRef1 = SubscriptionService.ParseContent(refYaml1);
        HydratedSubscription? prevSub = null;
        HydratedSubscription? savedSub = null;
        AssertInvalidates("TryCommitSubscriptionRefresh(ticket)", () =>
            Assert.True(ctrl.Store.TryCommitSubscriptionRefresh(
                in subTicket, parsedRef1, refYaml1, null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                out _, out prevSub, out savedSub)));

        // 6. TryRestoreSubscriptionContent
        var restoreCand = prevSub!.Clone(true);
        restoreCand.Nodes = [new ProxyNode { Name = "S1-Restored", Type = "socks5", Server = "127.0.0.1", Port = 3014 }];
        restoreCand.Raw = "proxies:\n  - { name: S1-Restored, type: socks5, server: 127.0.0.1, port: 3014 }\n";
        AssertInvalidates("TryRestoreSubscriptionContent", () =>
            Assert.True(ctrl.Store.TryRestoreSubscriptionContent(sub1.Id, restoreCand, out prevSub, out savedSub)));

        // 8. TryRollbackSubscriptionContent
        AssertInvalidates("TryRollbackSubscriptionContent", () =>
            Assert.True(ctrl.Store.TryRollbackSubscriptionContent(
                sub1.Id, savedSub!.ObjectGeneration, savedSub.ContentRevision, prevSub!, out _)));

        // 9. RemoveSubscription (removing active sub1 switches ActiveSub to sub2)
        AssertInvalidates("RemoveSubscription", () => Assert.True(ctrl.Store.RemoveSubscription(sub1.Id)));
        Assert.Equal(sub2.Id, ctrl.CaptureCurrentDesiredSnapshot().EffectiveProfileId);

        // 10. SaveCustomNode, toggle Enabled (SetCustomNodeEnabled), SaveCustomNodesBatch, RemoveCustomNode
        AssertInvalidates("SaveCustomNode(add)", () => ctrl.Store.SaveCustomNode(new CustomNodeRecord
        {
            Id = "cache-cn-1",
            Enabled = true,
            Node = new ProxyNode { Name = "Cache-CN-1", Type = "socks5", Server = "127.0.0.1", Port = 3021 }
        }));
        AssertInvalidates("SetCustomNodeEnabled(false)", () =>
        {
            var cn = ctrl.Store.GetCustomNode("cache-cn-1")!;
            cn.Enabled = false;
            ctrl.Store.SaveCustomNode(cn);
        });
        AssertInvalidates("SaveCustomNodesBatch", () => ctrl.Store.SaveCustomNodesBatch(
            [new ProxyNode { Name = "Cache-CN-Batch", Type = "socks5", Server = "127.0.0.1", Port = 3022 }]));
        AssertInvalidates("RemoveCustomNode", () => Assert.True(ctrl.Store.RemoveCustomNode("cache-cn-1")));

        // 11. SaveLocalRule, ApplyQuickLocalRule, RemoveLocalRule
        AssertInvalidates("SaveLocalRule", () => ctrl.Store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "cache-lr-1",
            Name = "Cache Local Rule",
            Mode = "structured",
            MatchType = "domain_suffix",
            Target = "direct",
            Values = ["cache-lr.example"],
            Enabled = true
        }));
        AssertInvalidates("ApplyQuickLocalRule", () =>
            Assert.True(ctrl.Store.ApplyQuickLocalRule("domain_suffix", "quick-cache.example", "reject").Plan.Changed));
        AssertInvalidates("RemoveLocalRule", () => Assert.True(ctrl.Store.RemoveLocalRule("cache-lr-1")));

        // 12. SaveCustomRuleSet, TryUpdateCustomRuleSetMetadata, TryCommitCustomRuleSetRefresh, TryRollback, Remove
        AssertInvalidates("SaveCustomRuleSet", () => ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "cache-crs-1",
            Name = "Cache CRS",
            Url = "https://rules.example/cache.list",
            Target = "direct",
            Enabled = true,
            Rules = ["DOMAIN-SUFFIX,crs-a.example,DIRECT"]
        }));
        AssertInvalidates("TryUpdateCustomRuleSetMetadata(Target)", () =>
            Assert.True(ctrl.Store.TryUpdateCustomRuleSetMetadata("cache-crs-1", e => e.Target = "reject")));
        Assert.True(ctrl.Store.TryBeginCustomRuleSetRefresh("cache-crs-1", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out var crsTicket));
        HydratedCustomRuleSet? prevCrs = null;
        HydratedCustomRuleSet? savedCrs = null;
        AssertInvalidates("TryCommitCustomRuleSetRefresh(ticket)", () =>
            Assert.True(ctrl.Store.TryCommitCustomRuleSetRefresh(
                in crsTicket, ["DOMAIN-SUFFIX,crs-b.example,REJECT"], null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                out _, out prevCrs, out savedCrs)));
        var crsLatest = ctrl.Store.GetCustomRuleSet("cache-crs-1")!;
        AssertInvalidates("TryRollbackCustomRuleSetContent", () =>
            Assert.True(ctrl.Store.TryRollbackCustomRuleSetContent(
                "cache-crs-1", crsLatest.ObjectGeneration, crsLatest.ContentRevision, prevCrs!, out _)));
        AssertInvalidates("RemoveCustomRuleSet", () => Assert.True(ctrl.Store.RemoveCustomRuleSet("cache-crs-1")));

        // 13. SelectedNode setter, CommitRoutingSelection, SetNodeOverride (set + clear)
        AssertInvalidates("SelectedNode setter", () => ctrl.Store.SelectedNode = AppConstants.FallbackGroup);
        AssertInvalidates("CommitRoutingSelection", () => ctrl.Store.CommitRoutingSelection(
            AppConstants.SmartGroup,
            new ManagedNodeOverride { ProfileId = sub2.Id, Group = AppConstants.SmartGroup, Name = "S2-Node-A" },
            updateOverride: true));
        AssertInvalidates("SetNodeOverride(clear)", () => ctrl.Store.SetNodeOverride(null));

        // 14. ReplaceSnapshot (advances StoreEpoch + StoreMutationVersion + CustomNodesVersion)
        var exported = ctrl.Store.ExportSnapshot();
        exported.Settings.MixedPort = 7912;
        var epochBefore = ctrl.Store.StoreEpoch;
        AssertInvalidates("ReplaceSnapshot", () => ctrl.Store.ReplaceSnapshot(exported));
        Assert.Equal(epochBefore + 1, ctrl.Store.StoreEpoch);

        // 15. Controller async mutation path also invalidates cache cleanly
        var snapBeforeAsync = ctrl.CaptureCurrentDesiredSnapshot();
        await ctrl.SetClashModeAsync("global");
        var snapAfterAsync = ctrl.CaptureCurrentDesiredSnapshot();
        Assert.False(ReferenceEquals(snapBeforeAsync, snapAfterAsync));
        Assert.Equal("global", snapAfterAsync.SettingsSnapshot.ClashMode);
        Assert.Equal(ctrl.CaptureCurrentDesiredSnapshotUncached().Fingerprint, snapAfterAsync.Fingerprint);
    }

    [Fact]
    public async Task ServiceHooks_Contract_SingleLifecycleEntryGate_SinglePersistenceCommit_And_NonDuplicatedCompensation()
    {
        var dir = Path.Combine(_tempDir, "hooks-contract");
        var noBin = Path.Combine(_tempDir, "hooks-contract-no-bin");
        Directory.CreateDirectory(noBin);
        using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new Wave2NoopProxyBackend());
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "en";
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.UseBuiltinRules = false;
            s.BlockQuic = false;
        });

        var subA = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "hc-sub-a",
            Name = "HC Sub A",
            Url = "https://hc-a.example/sub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HC-A-1", Type = "socks5", Server = "127.0.0.1", Port = 4001 }],
            Raw = "proxies:\n  - { name: HC-A-1, type: socks5, server: 127.0.0.1, port: 4001 }\n"
        }, makeActiveIfNone: true);
        var subB = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "hc-sub-b",
            Name = "HC Sub B",
            Url = "https://hc-b.example/sub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HC-B-1", Type = "socks5", Server = "127.0.0.1", Port = 4002 }],
            Raw = "proxies:\n  - { name: HC-B-1, type: socks5, server: 127.0.0.1, port: 4002 }\n"
        }, makeActiveIfNone: false);
        // Complete one-time lazy DNS schema backfill before asserting single-commit mutation deltas
        _ = ctrl.Store.GetSubscription(subA.Id);
        _ = ctrl.Store.GetSubscription(subB.Id);

        var stateChangedCount = 0;
        var txLogs = new List<string>();
        ctrl.StateChanged += () => Interlocked.Increment(ref stateChangedCount);
        ctrl.LogAdded += entry => { lock (txLogs) txLogs.Add(entry.Line); };

        // --- Contract 2: Single AppStore persistence commit per single-entity business mutation (stopped) ---
        async Task AssertSingleCommitAsync(string label, Func<Task> op)
        {
            var mv0 = ctrl.Store.StoreMutationVersion;
            await op();
            Assert.True(ctrl.Store.StoreMutationVersion == mv0 + 1,
                $"{label}: expected exactly 1 AppStore commit, saw {ctrl.Store.StoreMutationVersion - mv0}");
        }

        await AssertSingleCommitAsync("SaveLocalRuleAsync", () => ctrl.SaveLocalRuleAsync(new LocalRuleRecord
        {
            Id = "hc-lr-1",
            Name = "HC Rule",
            Mode = "structured",
            MatchType = "domain_suffix",
            Target = "direct",
            Values = ["hc-rule.example"],
            Enabled = true
        }));
        await AssertSingleCommitAsync("AddQuickLocalRuleAsync", () =>
            ctrl.AddQuickLocalRuleAsync("domain_suffix", "hc-quick.example", "reject"));
        await AssertSingleCommitAsync("RemoveLocalRuleAsync", () => ctrl.RemoveLocalRuleAsync("hc-lr-1"));
        await AssertSingleCommitAsync("SaveCustomNodeAsync", () => ctrl.SaveCustomNodeAsync(new CustomNodeRecord
        {
            Id = "hc-cn-1",
            Enabled = true,
            Node = new ProxyNode { Name = "HC-CN-1", Type = "socks5", Server = "127.0.0.1", Port = 4010 }
        }));
        await AssertSingleCommitAsync("RemoveCustomNodeAsync", () => ctrl.RemoveCustomNodeAsync("hc-cn-1"));
        await AssertSingleCommitAsync("SaveRemoteRuleSetAsync", () => ctrl.SaveRemoteRuleSetAsync(new HydratedCustomRuleSet
        {
            Id = "hc-crs-1",
            Name = "HC CRS",
            Url = "https://hc.example/rules.list",
            Target = "direct",
            Enabled = true,
            Rules = ["DOMAIN-SUFFIX,hc-crs.example,DIRECT"]
        }));
        await AssertSingleCommitAsync("RemoveRemoteRuleSetAsync", () => ctrl.RemoveRemoteRuleSetAsync("hc-crs-1"));
        await AssertSingleCommitAsync("SetSmartModeAsync", () => ctrl.SetSmartModeAsync("latency"));
        await AssertSingleCommitAsync("SetLogLevelAsync", () => ctrl.SetLogLevelAsync("debug"));
        await AssertSingleCommitAsync("UpdateSubscriptionMetadataAsync", () =>
            ctrl.UpdateSubscriptionMetadataAsync(subA.Id, "HC Sub A Renamed", subA.Url, 120, false));
        await AssertSingleCommitAsync("ActivateSubscriptionAsync(stopped)", () => ctrl.ActivateSubscriptionAsync(subB.Id));
        await AssertSingleCommitAsync("ActivateSubscriptionAsync(back to A)", () => ctrl.ActivateSubscriptionAsync(subA.Id));

        Assert.Equal(RuntimeConsistencyState.SavedPendingStart, ctrl.ConfigApplyState);
        Assert.True(Volatile.Read(ref stateChangedCount) >= 10);
        lock (txLogs)
        {
            Assert.Contains(txLogs, static l => l.Contains("UpdateSubscriptionMetadata", StringComparison.Ordinal));
            Assert.Contains(txLogs, static l => l.Contains("ActivateProfile", StringComparison.Ordinal));
        }

        // --- Contract 1: Single core lifecycle scheduling entry gate (Operations / CoreLifecycleLane) across Start/Restart/Stop ---
        var startInLane = false;
        var stopInLane = false;
        var reloadInLane = false;
        ctrl.Runtime.StartCoreTestHook = (_, _) =>
        {
            startInLane = ctrl.Runtime.IsInLifecycleLane;
            ctrl.Runtime.ForceCoreRunningForTest = true;
            return Task.CompletedTask;
        };
        ctrl.Runtime.StopCoreTestHook = () =>
        {
            stopInLane = ctrl.Runtime.IsInLifecycleLane;
            ctrl.Runtime.ForceCoreRunningForTest = false;
            return Task.CompletedTask;
        };
        ctrl.HotReloadTestHook = (_, _, _, _) =>
        {
            reloadInLane = ctrl.Runtime.IsInLifecycleLane;
            return Task.FromResult(true);
        };

        var entry0 = ctrl.Runtime.LifecycleEntryCount;
        await ctrl.StartCoreAsync();
        Assert.True(startInLane);
        Assert.Equal(entry0 + 1, ctrl.Runtime.LifecycleEntryCount);
        Assert.Equal(1, ctrl.Runtime.StartCallCount);
        Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);

        await ctrl.RestartCoreIfRunningAsync();
        Assert.True(reloadInLane);
        Assert.Equal(entry0 + 2, ctrl.Runtime.LifecycleEntryCount);
        Assert.Equal(1, ctrl.Runtime.HotReloadCallCount);
        Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);

        await ctrl.StopCoreAsync();
        Assert.True(stopInLane);
        Assert.Equal(entry0 + 3, ctrl.Runtime.LifecycleEntryCount);
        Assert.Equal(1, ctrl.Runtime.StopCallCount);
        Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);

        // --- Contract 3: Non-duplicated failure compensation (single rollback/recovery entry on failed mutation) ---
        await ctrl.StartCoreAsync();
        ctrl.Runtime.StartCoreTestHook = null;
        ctrl.Runtime.StopCoreTestHook = null;

        // 3a. Failed SaveLocalRuleAsync: exactly 1 save + 1 rollback commit, exactly 1 recovery reload (not 2)
        var reloadedYamls = new List<string>();
        ctrl.HotReloadTestHook = (_, _, built, _) =>
        {
            lock (reloadedYamls) reloadedYamls.Add(built.Yaml);
            return Task.FromResult(!built.Yaml.Contains("fail-single-comp.example", StringComparison.Ordinal));
        };
        var mvBeforeRuleFail = ctrl.Store.StoreMutationVersion;
        var entryBeforeRuleFail = ctrl.Runtime.LifecycleEntryCount;
        await Assert.ThrowsAnyAsync<Exception>(() => ctrl.SaveLocalRuleAsync(new LocalRuleRecord
        {
            Id = "hc-fail-lr",
            Name = "Fail Once",
            Mode = "structured",
            MatchType = "domain_suffix",
            Target = "reject",
            Values = ["fail-single-comp.example"],
            Enabled = true
        }));
        Assert.Equal(mvBeforeRuleFail + 2, ctrl.Store.StoreMutationVersion); // 1 save + 1 rollback
        Assert.Equal(entryBeforeRuleFail + 2, ctrl.Runtime.LifecycleEntryCount); // 1 apply + 1 recovery
        Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);
        lock (reloadedYamls) Assert.Equal(2, reloadedYamls.Count); // 1 failed apply + 1 single rollback reload
        Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConfigApplyState);

        // 3b. Failed ActivateSubscriptionAsync: 0 store commits, single in-lane compensation reload, 0 reentrancy
        var reloadedProfiles = new List<string>();
        ctrl.HotReloadTestHook = (prof, _, _, _) =>
        {
            lock (reloadedProfiles) reloadedProfiles.Add(prof.Id);
            return Task.FromResult(prof.Id != subB.Id);
        };
        var mvBeforeActFail = ctrl.Store.StoreMutationVersion;
        var entryBeforeActFail = ctrl.Runtime.LifecycleEntryCount;
        await Assert.ThrowsAnyAsync<Exception>(() => ctrl.ActivateSubscriptionAsync(subB.Id));
        Assert.Equal(mvBeforeActFail, ctrl.Store.StoreMutationVersion); // pre-commit failure -> 0 store commits
        Assert.Equal(entryBeforeActFail + 1, ctrl.Runtime.LifecycleEntryCount); // single CoreLifecycleLane entry!
        Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);
        lock (reloadedProfiles) Assert.Equal([subB.Id, subA.Id], reloadedProfiles); // 1 failed apply + 1 compensation
        Assert.Equal(subA.Id, ctrl.Store.ActiveSubId);
        Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConfigApplyState);
        Assert.Empty(ctrl.Transactions.ListPending());

        // 3c. Failed SaveRawSubscriptionContentAsync: 0 store commits, single in-lane compensation reload
        reloadedYamls.Clear();
        ctrl.HotReloadTestHook = (_, _, built, _) =>
        {
            lock (reloadedYamls) reloadedYamls.Add(built.Yaml);
            return Task.FromResult(!built.Yaml.Contains("Raw-Fail-Node", StringComparison.Ordinal));
        };
        var mvBeforeRawFail = ctrl.Store.StoreMutationVersion;
        var entryBeforeRawFail = ctrl.Runtime.LifecycleEntryCount;
        const string badRaw = "proxies:\n  - { name: Raw-Fail-Node, type: socks5, server: 127.0.0.1, port: 4099 }\n";
        await Assert.ThrowsAnyAsync<Exception>(() => ctrl.SaveRawSubscriptionContentAsync(subA.Id, badRaw));
        Assert.Equal(mvBeforeRawFail, ctrl.Store.StoreMutationVersion);
        Assert.Equal(entryBeforeRawFail + 1, ctrl.Runtime.LifecycleEntryCount);
        Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);
        lock (reloadedYamls) Assert.Equal(2, reloadedYamls.Count); // 1 failed apply + 1 compensation
        Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConfigApplyState);
        Assert.Empty(ctrl.Transactions.ListPending());

        ctrl.Runtime.ForceCoreRunningForTest = false;
    }

    private static byte[] CreateSyntheticPeBytes(byte versionTag)
    {
        var bytes = new byte[600 * 1024];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3C, 4), 128);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(128, 4));
        bytes[200] = versionTag;
        return bytes;
    }

    [Fact]
    public async Task UpdateGeoDataAndCore_CommitOrRestartFailureWithFailedRollback_PreservesRecoveryRequiredJournal()
    {
        // --- Part 1: UpdateGeoDataSafelyAsync commit failure after StopForCommitAsync + failed rollback restart ---
        {
            var dir = Path.Combine(_tempDir, "p1-geodata-commit-fail");
            var emptyBin = Path.Combine(dir, "no-bin");
            Directory.CreateDirectory(dir);
            using var ctrl = new DartController(dir, bundledBinDirectory: emptyBin, proxyBackend: new MockSystemProxyBackend());
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-geo",
                Name = "Geo Sub",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "G1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);

            Directory.CreateDirectory(ctrl.Core.CoreDataDirectory);
            var oldFgd = CreateSyntheticFgdBytes(1_700_001_000);
            File.WriteAllBytes(ctrl.Core.FletchGeoDataPath, oldFgd);

            var failStart = false;
            ctrl.Runtime.StartCoreTestHook = (_, _) =>
            {
                if (failStart) throw new InvalidOperationException("Simulated GeoData rollback restart failure");
                ctrl.Runtime.ForceCoreRunningForTest = true;
                return Task.CompletedTask;
            };
            ctrl.Runtime.StopCoreTestHook = () =>
            {
                ctrl.Runtime.ForceCoreRunningForTest = false;
                return Task.CompletedTask;
            };
            await ctrl.StartCoreAsync();

            var stateChangedCount = 0;
            ctrl.StateChanged += () => Interlocked.Increment(ref stateChangedCount);
            failStart = true;
            ctrl.Updates.UpdateGeoDataTestHook = async (beforeCommitAsync, _) =>
            {
                await beforeCommitAsync!();
                throw new IOException("Simulated staged GeoData commit failure");
            };

            var ex = await Assert.ThrowsAsync<OperationRecoveryException>(() => ctrl.UpdateGeoDataSafelyAsync());
            Assert.Equal(OperationResultStatus.FailedWithRecoveryRequired, ex.Status);
            Assert.IsType<IOException>(ex.InnerException);
            Assert.IsType<InvalidOperationException>(ex.RecoveryException);
            Assert.Equal(CoreRuntimeState.Faulted, ctrl.RuntimeState);
            Assert.Equal(RuntimeConsistencyState.Unknown, ctrl.ConfigApplyState);
            Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
            Assert.Equal(1, ctrl.PendingRecoveryCount);
            Assert.True(Volatile.Read(ref stateChangedCount) >= 1);

            var pending = Assert.Single(ctrl.Transactions.ListPending());
            Assert.Equal("UpdateGeoData", pending.OperationType);
            Assert.Equal("RecoveryRequired", pending.Phase);
            Assert.Contains("Simulated GeoData rollback restart failure", pending.FailureReason ?? "", StringComparison.Ordinal);

            // Persisted on disk for fresh journal reader (must NOT have been completed/erased!)
            var persisted = Assert.Single(new TransactionJournal(dir).ListPending());
            Assert.Equal(pending.TransactionId, persisted.TransactionId);
            Assert.Equal("RecoveryRequired", persisted.Phase);
            Assert.Equal(oldFgd, File.ReadAllBytes(ctrl.Core.FletchGeoDataPath));
        }

        // --- Part 2: UpdateFletchCoreSafelyAsync commit failure after StopForCommitAsync + failed rollback restart ---
        {
            var dir = Path.Combine(_tempDir, "p1-core-commit-fail");
            var emptyBin = Path.Combine(dir, "no-bin");
            Directory.CreateDirectory(dir);
            using var ctrl = new DartController(dir, bundledBinDirectory: emptyBin, proxyBackend: new MockSystemProxyBackend());
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-core",
                Name = "Core Sub",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "C1", Type = "socks5", Server = "127.0.0.1", Port = 1082 }]
            }, makeActiveIfNone: true);

            Directory.CreateDirectory(ctrl.Core.FletchDirectory);
            var targetBin = Path.Combine(ctrl.Core.FletchDirectory, AppConstants.FletchBinaryName);
            var oldPe = CreateSyntheticPeBytes(0x11);
            File.WriteAllBytes(targetBin, oldPe);

            var failStart = false;
            ctrl.Runtime.StartCoreTestHook = (_, _) =>
            {
                if (failStart) throw new InvalidOperationException("Simulated Core rollback restart failure");
                ctrl.Runtime.ForceCoreRunningForTest = true;
                return Task.CompletedTask;
            };
            ctrl.Runtime.StopCoreTestHook = () =>
            {
                ctrl.Runtime.ForceCoreRunningForTest = false;
                return Task.CompletedTask;
            };
            await ctrl.StartCoreAsync();

            var stateChangedCount = 0;
            ctrl.StateChanged += () => Interlocked.Increment(ref stateChangedCount);
            failStart = true;
            ctrl.Updates.DownloadFletchCoreTestHook = async (beforeCommitAsync, _) =>
            {
                await beforeCommitAsync!();
                File.Copy(targetBin, ctrl.Core.FletchPreviousBinaryPath, overwrite: true);
                File.WriteAllBytes(targetBin, CreateSyntheticPeBytes(0x22));
                throw new IOException("Simulated core binary commit failure");
            };

            var ex = await Assert.ThrowsAsync<OperationRecoveryException>(() => ctrl.UpdateFletchCoreSafelyAsync());
            Assert.Equal(OperationResultStatus.FailedWithRecoveryRequired, ex.Status);
            Assert.IsType<IOException>(ex.InnerException);
            Assert.IsType<InvalidOperationException>(ex.RecoveryException);
            Assert.Equal(CoreRuntimeState.Faulted, ctrl.RuntimeState);
            Assert.Equal(RuntimeConsistencyState.Unknown, ctrl.ConfigApplyState);
            Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
            Assert.Equal(1, ctrl.PendingRecoveryCount);
            Assert.True(Volatile.Read(ref stateChangedCount) >= 1);

            var pending = Assert.Single(ctrl.Transactions.ListPending());
            Assert.Equal("UpdateCoreBinary", pending.OperationType);
            Assert.Equal("RecoveryRequired", pending.Phase);
            Assert.Contains("Simulated Core rollback restart failure", pending.FailureReason ?? "", StringComparison.Ordinal);

            // Persisted on disk AND previous valid binary bytes were force-restored from .prev
            var persisted = Assert.Single(new TransactionJournal(dir).ListPending());
            Assert.Equal(pending.TransactionId, persisted.TransactionId);
            Assert.Equal("RecoveryRequired", persisted.Phase);
            Assert.Equal(oldPe, File.ReadAllBytes(targetBin));
        }

        // --- Part 3: Post-commit restart failure with successful rollback restores .prev and completes journal cleanly ---
        {
            var dir = Path.Combine(_tempDir, "p1-core-rollback-ok");
            var emptyBin = Path.Combine(dir, "no-bin");
            Directory.CreateDirectory(dir);
            using var ctrl = new DartController(dir, bundledBinDirectory: emptyBin, proxyBackend: new MockSystemProxyBackend());
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-rb",
                Name = "Rollback Sub",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "R1", Type = "socks5", Server = "127.0.0.1", Port = 1083 }]
            }, makeActiveIfNone: true);

            Directory.CreateDirectory(ctrl.Core.FletchDirectory);
            var targetBin = Path.Combine(ctrl.Core.FletchDirectory, AppConstants.FletchBinaryName);
            var oldPe = CreateSyntheticPeBytes(0x31);
            var newPe = CreateSyntheticPeBytes(0x32);
            File.WriteAllBytes(targetBin, oldPe);

            var startCalls = 0;
            ctrl.Runtime.StartCoreTestHook = (_, _) =>
            {
                var call = Interlocked.Increment(ref startCalls);
                if (call == 2) throw new InvalidOperationException("New core binary crashed on start");
                ctrl.Runtime.ForceCoreRunningForTest = true;
                return Task.CompletedTask;
            };
            ctrl.Runtime.StopCoreTestHook = () =>
            {
                ctrl.Runtime.ForceCoreRunningForTest = false;
                return Task.CompletedTask;
            };
            await ctrl.StartCoreAsync();

            var stateChangedCount = 0;
            ctrl.StateChanged += () => Interlocked.Increment(ref stateChangedCount);
            ctrl.Updates.DownloadFletchCoreTestHook = async (beforeCommitAsync, _) =>
            {
                await beforeCommitAsync!();
                File.Copy(targetBin, ctrl.Core.FletchPreviousBinaryPath, overwrite: true);
                File.WriteAllBytes(targetBin, newPe);
                ctrl.Core.InvalidateBinaryCache();
                return "9.9.9";
            };

            var startEx = await Assert.ThrowsAsync<InvalidOperationException>(() => ctrl.UpdateFletchCoreSafelyAsync());
            Assert.Contains("New core binary crashed on start", startEx.Message, StringComparison.Ordinal);
            Assert.Equal(3, Volatile.Read(ref startCalls)); // initial start + failed new start + successful rollback start
            Assert.Equal(oldPe, File.ReadAllBytes(targetBin)); // .prev force-restored despite valid PE header on newPe!
            Assert.Empty(ctrl.Transactions.ListPending());
            Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConfigApplyState);
            Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);
            Assert.True(Volatile.Read(ref stateChangedCount) >= 1);
            ctrl.Runtime.ForceCoreRunningForTest = false;
        }
    }

    private sealed class LoopbackMockClashApiServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts;
        private readonly Task _loopTask;

        public int Port { get; }

        public LoopbackMockClashApiServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _loopTask = Task.Run(RunLoopAsync);
        }

        private async Task RunLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                try
                {
                    var (requestLine, _) = await ReadHttpRequestAsync(stream, _cts.Token);
                    if (string.IsNullOrEmpty(requestLine)) return;

                    var parts = requestLine.Split(' ');
                    var method = parts.Length > 0 ? parts[0] : "GET";
                    var path = parts.Length > 1 ? parts[1] : "/";

                    int statusCode;
                    string statusText;
                    string responseBody;

                    if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                        path.StartsWith("/traffic", StringComparison.Ordinal))
                    {
                        await Task.Delay(250, _cts.Token);
                        (statusCode, statusText, responseBody) = (200, "OK", "{\"up\":0,\"down\":0}\n");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.StartsWith("/connections", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"uploadTotal":0,"downloadTotal":0,"connections":[]}""");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.StartsWith("/configs", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"mode":"rule"}""");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.Contains("/delay?", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"delay":25}""");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.Equals("/proxies", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"proxies":{"DIRECT":{"name":"DIRECT","type":"Direct"}}}""");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.StartsWith("/proxies/", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"name":"Proxy","type":"Selector","now":"DIRECT","all":["DIRECT"]}""");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.StartsWith("/rules", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"rules":[{"type":"Match","payload":"","proxy":"DIRECT"}]}""");
                    }
                    else if (method.Equals("PUT", StringComparison.OrdinalIgnoreCase) ||
                             method.Equals("PATCH", StringComparison.OrdinalIgnoreCase) ||
                             method.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
                    {
                        (statusCode, statusText, responseBody) = (204, "No Content", "");
                    }
                    else
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", "{}");
                    }

                    var bodyBytes = Encoding.UTF8.GetBytes(responseBody);
                    var headerBytes = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {statusCode} {statusText}\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(headerBytes, _cts.Token);
                    if (bodyBytes.Length > 0) await stream.WriteAsync(bodyBytes, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                    try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                    var drainBuf = new byte[512];
                    using var drainCts = new CancellationTokenSource(100);
                    try { while (await stream.ReadAsync(drainBuf, drainCts.Token) > 0) { } } catch { }
                }
                catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { await _loopTask; } catch { }
            _cts.Dispose();
        }
    }

    private static HydratedSubscription CreateParsedTestSub(string id, string name, string yaml, string url = "", int autoUpdateMinutes = 0, long updatedAt = 0)
    {
        var parsed = SubscriptionService.ParseContent(yaml);
        return new HydratedSubscription
        {
            Id = id,
            Name = name,
            Url = url,
            AutoUpdateMinutes = autoUpdateMinutes,
            UpdatedAt = updatedAt,
            Format = parsed.Format,
            Nodes = parsed.Nodes,
            PolicyGroups = parsed.PolicyGroups,
            ClashRules = parsed.ClashRules,
            ClashRuleProviders = parsed.ClashRuleProviders,
            ClashProxyProviders = parsed.ClashProxyProviders,
            ClashHosts = parsed.ClashHosts,
            ClashDns = parsed.ClashDns,
            Raw = yaml
        };
    }

    [Fact]
    public async Task DeactivatedSubscriptions_BackupExportRestoreAndControllerRestart_FullMatrix()
    {
        const string subAYaml = """
            proxies:
              - { name: "SubA-HK-01", type: socks5, server: 127.0.0.1, port: 2101 }
            proxy-groups:
              - { name: "✈️ AirportA", type: select, proxies: ["SubA-HK-01"] }
            rules:
              - DOMAIN-SUFFIX,suba.example,✈️ AirportA
              - MATCH,✈️ AirportA
            """;
        const string subBYaml = """
            proxies:
              - { name: "SubB-JP-01", type: socks5, server: 127.0.0.1, port: 2102 }
            proxy-groups:
              - { name: "✈️ AirportB", type: select, proxies: ["SubB-JP-01"] }
            rules:
              - DOMAIN-SUFFIX,subb.example,✈️ AirportB
              - MATCH,✈️ AirportB
            """;

        // --- Scenario A: Multiple subscriptions + enabled local nodes, running core ---
        {
            var dirA = Path.Combine(_tempDir, "xfeat-deact-bak-a");
            var emptyBinA = Path.Combine(dirA, "no-bin");
            var backupPathA = Path.Combine(_tempDir, "xfeat-deact-bak-a.json");
            var proxyA = new MockSystemProxyBackend();
            await using var apiA = new LoopbackMockClashApiServer();
            var (mixedA, _) = AllocateTwoFreePorts();

            using (var ctrl = new DartController(dirA, emptyBinA, proxyA))
            {
                ctrl.Store.UpdateSettings(s =>
                {
                    s.Language = "en";
                    s.EnableTun = false;
                    s.AutoSetSystemProxy = false;
                    s.UseBuiltinRules = false;
                    s.BlockQuic = false;
                    s.MixedPort = mixedA;
                    s.ClashApiPort = apiA.Port;
                });

                var subA = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-a", "Sub A", subAYaml), makeActiveIfNone: true);
                _ = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-b", "Sub B", subBYaml), makeActiveIfNone: false);
                await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
                {
                    Id = "local-a",
                    Enabled = true,
                    Node = new ProxyNode { Name = "Local-A", Type = "socks5", Server = "127.0.0.1", Port = 2111 }
                });
                var localB = await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
                {
                    Id = "local-b",
                    Enabled = true,
                    Node = new ProxyNode { Name = "Local-B", Type = "socks5", Server = "127.0.0.1", Port = 2112 }
                });

                BuiltCoreConfig? lastBuilt = null;
                ctrl.Runtime.StartCoreTestHook = (prep, _) =>
                {
                    lastBuilt = prep.Built;
                    ctrl.Runtime.ForceCoreRunningForTest = true;
                    return Task.CompletedTask;
                };
                ctrl.Runtime.StopCoreTestHook = () =>
                {
                    ctrl.Runtime.ForceCoreRunningForTest = false;
                    return Task.CompletedTask;
                };
                ctrl.HotReloadTestHook = (_, _, built, _) =>
                {
                    lastBuilt = built;
                    return Task.FromResult(true);
                };

                await ctrl.StartCoreAsync();
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.Equal(subA.Id, ctrl.Store.ActiveSubId);

                // Deactivate subscriptions -> switches running core to pure local nodes
                await ctrl.DeactivateSubscriptionAsync();
                Assert.Null(ctrl.Store.ActiveSubId);
                Assert.Equal(AppConstants.CustomOnlyProfileId, ctrl.GetEffectiveActiveProfileId());
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.NotNull(lastBuilt);
                Assert.Contains("Local-A", lastBuilt!.Yaml, StringComparison.Ordinal);
                Assert.Contains("Local-B", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.DoesNotContain("SubA-HK-01", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.DoesNotContain("✈️ AirportA", lastBuilt.Yaml, StringComparison.Ordinal);

                // Export backup while deactivated
                ctrl.Backups.ExportBackup(backupPathA);
                using (var exportedDoc = JsonDocument.Parse(File.ReadAllText(backupPathA)))
                {
                    Assert.True(exportedDoc.RootElement.GetProperty("data").TryGetProperty("activeSub", out var activeEl));
                    Assert.Equal(JsonValueKind.Null, activeEl.ValueKind);
                }

                // Mutate live state: activate sub-a and remove Local-B
                await ctrl.ActivateSubscriptionAsync(subA.Id);
                Assert.True(await ctrl.RemoveCustomNodeAsync(localB.Id));
                Assert.Equal(subA.Id, ctrl.Store.ActiveSubId);
                Assert.Null(ctrl.Store.GetCustomNode(localB.Id));
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.Contains("SubA-HK-01", lastBuilt.Yaml, StringComparison.Ordinal);

                // Restore backup while core is running
                var sel = ctrl.Backups.SelectBackupFile(backupPathA);
                var startErr = await ctrl.RestoreSelectedBackupAsync(sel.Token);
                Assert.Null(startErr);
                Assert.Null(ctrl.Store.ActiveSubId);
                Assert.Equal(AppConstants.CustomOnlyProfileId, ctrl.GetEffectiveActiveProfileId());
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.Contains("Local-A", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.Contains("Local-B", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.DoesNotContain("SubA-HK-01", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.DoesNotContain("SubB-JP-01", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.DoesNotContain("✈️ AirportA", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.DoesNotContain("✈️ AirportB", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.Empty(ctrl.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);

                await ctrl.ShutdownAsync();
            }

            // Fresh controller restart + ReconcileStartupConsistencyAsync preserves deactivated state
            using (var ctrlRestart = new DartController(dirA, emptyBinA, proxyA))
            {
                await ctrlRestart.ReconcileStartupConsistencyAsync();
                Assert.Null(ctrlRestart.Store.ActiveSubId);
                Assert.Equal(AppConstants.CustomOnlyProfileId, ctrlRestart.GetEffectiveActiveProfileId());
                Assert.Empty(ctrlRestart.Transactions.ListPending());
                Assert.Equal(RecoveryHealthState.Healthy, ctrlRestart.RecoverySummary.State);
                await ctrlRestart.ShutdownAsync();
            }
        }

        // --- Scenario B: Multiple subscriptions + NO enabled local nodes, running core stops cleanly ---
        {
            var dirB = Path.Combine(_tempDir, "xfeat-deact-bak-b");
            var emptyBinB = Path.Combine(dirB, "no-bin");
            var backupPathB = Path.Combine(_tempDir, "xfeat-deact-bak-b.json");
            var proxyB = new MockSystemProxyBackend();
            await using var apiB = new LoopbackMockClashApiServer();
            var (mixedB, _) = AllocateTwoFreePorts();

            using (var ctrl = new DartController(dirB, emptyBinB, proxyB))
            {
                ctrl.Store.UpdateSettings(s =>
                {
                    s.Language = "en";
                    s.EnableTun = false;
                    s.AutoSetSystemProxy = false;
                    s.UseBuiltinRules = false;
                    s.BlockQuic = false;
                    s.MixedPort = mixedB;
                    s.ClashApiPort = apiB.Port;
                });

                var subA = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-a", "Sub A", subAYaml), makeActiveIfNone: true);
                _ = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-b", "Sub B", subBYaml), makeActiveIfNone: false);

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

                await ctrl.DeactivateSubscriptionAsync();
                Assert.Null(ctrl.Store.ActiveSubId);
                Assert.Null(ctrl.GetEffectiveActiveProfileId());
                ctrl.Backups.ExportBackup(backupPathB);

                // Activate sub-a and start mock core
                await ctrl.ActivateSubscriptionAsync(subA.Id);
                await ctrl.StartCoreAsync();
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.True(ctrl.Store.LastRunning);

                // Restore deactivated no-local-node backup -> core stops cleanly
                var sel = ctrl.Backups.SelectBackupFile(backupPathB);
                var startErr = await ctrl.RestoreSelectedBackupAsync(sel.Token);
                Assert.Null(startErr);
                Assert.False(ctrl.Runtime.IsCoreRunning);
                Assert.False(ctrl.Store.LastRunning);
                Assert.Null(ctrl.Store.ActiveSubId);
                Assert.Null(ctrl.GetEffectiveActiveProfileId());
                Assert.Empty(ctrl.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);

                await ctrl.ShutdownAsync();
            }

            using (var ctrlRestart = new DartController(dirB, emptyBinB, proxyB))
            {
                await ctrlRestart.ReconcileStartupConsistencyAsync();
                Assert.Null(ctrlRestart.Store.ActiveSubId);
                Assert.Null(ctrlRestart.GetEffectiveActiveProfileId());
                Assert.False(ctrlRestart.Store.LastRunning);
                Assert.Empty(ctrlRestart.Transactions.ListPending());
                Assert.Equal(RecoveryHealthState.Healthy, ctrlRestart.RecoverySummary.State);
                await ctrlRestart.ShutdownAsync();
            }
        }

        // --- Scenario C: Valid ActiveSub, Dangling ActiveSub, and Legacy pre-3.2.1 vs 3.2.1 JSON ---
        {
            var dirC = Path.Combine(_tempDir, "xfeat-deact-bak-c");
            var emptyBinC = Path.Combine(dirC, "no-bin");
            var baseBackupC = Path.Combine(_tempDir, "xfeat-deact-bak-c-base.json");
            var proxyC = new MockSystemProxyBackend();
            await using var apiC = new LoopbackMockClashApiServer();
            var (mixedC, _) = AllocateTwoFreePorts();

            string WriteMutatedBackup(string fileName, Action<JsonObject, JsonObject> mutate)
            {
                var root = JsonNode.Parse(File.ReadAllText(baseBackupC))!.AsObject();
                var data = root["data"]!.AsObject();
                mutate(root, data);
                var outPath = Path.Combine(_tempDir, fileName);
                File.WriteAllText(outPath, root.ToJsonString());
                return outPath;
            }

            using (var ctrl = new DartController(dirC, emptyBinC, proxyC))
            {
                ctrl.Store.UpdateSettings(s =>
                {
                    s.Language = "en";
                    s.EnableTun = false;
                    s.AutoSetSystemProxy = false;
                    s.UseBuiltinRules = false;
                    s.BlockQuic = false;
                    s.MixedPort = mixedC;
                    s.ClashApiPort = apiC.Port;
                });

                _ = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-a", "Sub A", subAYaml), makeActiveIfNone: true);
                _ = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-b", "Sub B", subBYaml), makeActiveIfNone: false);

                BuiltCoreConfig? lastBuilt = null;
                ctrl.Runtime.StartCoreTestHook = (prep, _) =>
                {
                    lastBuilt = prep.Built;
                    ctrl.Runtime.ForceCoreRunningForTest = true;
                    return Task.CompletedTask;
                };
                ctrl.Runtime.StopCoreTestHook = () =>
                {
                    ctrl.Runtime.ForceCoreRunningForTest = false;
                    return Task.CompletedTask;
                };
                ctrl.HotReloadTestHook = (_, _, built, _) =>
                {
                    lastBuilt = built;
                    return Task.FromResult(true);
                };

                await ctrl.StartCoreAsync();
                ctrl.Backups.ExportBackup(baseBackupC);

                // C1. Valid "activeSub": "sub-b"
                var validPath = WriteMutatedBackup("xfeat-c1-valid.json", (_, data) => data["activeSub"] = "sub-b");
                var sel1 = ctrl.Backups.SelectBackupFile(validPath);
                Assert.Null(await ctrl.RestoreSelectedBackupAsync(sel1.Token));
                Assert.Equal("sub-b", ctrl.Store.ActiveSubId);
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.Contains("SubB-JP-01", lastBuilt!.Yaml, StringComparison.Ordinal);
                Assert.Empty(ctrl.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);

                // C2. Dangling "activeSub": "deleted-sub" -> consistent fallback to first subscription ("sub-a")
                var danglingPath = WriteMutatedBackup("xfeat-c2-dangling.json", (_, data) => data["activeSub"] = "deleted-sub");
                var rawDanglingDoc = JsonSerializer.Deserialize(File.ReadAllText(danglingPath), DartJsonContext.Default.BackupDocument)!;
                Assert.Equal("deleted-sub", rawDanglingDoc.Data.ActiveSub);
                var expectedDanglingToken = BackupManifestVerifier.ComputeExpectedForSnapshot(rawDanglingDoc.Data).ToToken();
                var (validatedDangling, _) = BackupService.LoadAndValidateBackup(danglingPath);
                Assert.Equal("sub-a", validatedDangling.Data.ActiveSub);

                var sel2 = ctrl.Backups.SelectBackupFile(danglingPath);
                Assert.Null(await ctrl.RestoreSelectedBackupAsync(sel2.Token));
                Assert.Equal("sub-a", ctrl.Store.ActiveSubId);
                Assert.Equal("sub-a", new AppStore(dirC).ActiveSubId);
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.Contains("SubA-HK-01", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.Equal(expectedDanglingToken, BackupManifestVerifier.ComputeFromStore(ctrl.Store).ManifestToken);
                Assert.Empty(ctrl.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);

                // C3. Legacy "appVersion": "3.1.1" omitting "activeSub" -> falls back to "sub-a"
                await ctrl.ActivateSubscriptionAsync("sub-b");
                Assert.Equal("sub-b", ctrl.Store.ActiveSubId);
                var legacy311Path = WriteMutatedBackup("xfeat-c3-legacy311.json", (root, data) =>
                {
                    root["appVersion"] = "3.1.1";
                    data.Remove("activeSub");
                });
                var (validated311, _) = BackupService.LoadAndValidateBackup(legacy311Path);
                Assert.Equal("sub-a", validated311.Data.ActiveSub);

                var sel3 = ctrl.Backups.SelectBackupFile(legacy311Path);
                Assert.Null(await ctrl.RestoreSelectedBackupAsync(sel3.Token));
                Assert.Equal("sub-a", ctrl.Store.ActiveSubId);
                Assert.Equal("sub-a", new AppStore(dirC).ActiveSubId);
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.Contains("SubA-HK-01", lastBuilt.Yaml, StringComparison.Ordinal);
                Assert.Equal(
                    BackupManifestVerifier.ComputeExpectedForSnapshot(validated311.Data).ToToken(),
                    BackupManifestVerifier.ComputeFromStore(ctrl.Store).ManifestToken);
                Assert.Empty(ctrl.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);

                // C4. Unpatched "appVersion": "3.2.1" omitting "activeSub" -> preserves ActiveSubId == null
                var unpatched321Path = WriteMutatedBackup("xfeat-c4-unpatched321.json", (root, data) =>
                {
                    root["appVersion"] = "3.2.1";
                    data.Remove("activeSub");
                });
                var (validated321, _) = BackupService.LoadAndValidateBackup(unpatched321Path);
                Assert.Null(validated321.Data.ActiveSub);

                var sel4 = ctrl.Backups.SelectBackupFile(unpatched321Path);
                Assert.Null(await ctrl.RestoreSelectedBackupAsync(sel4.Token));
                Assert.Null(ctrl.Store.ActiveSubId);
                Assert.Null(ctrl.GetEffectiveActiveProfileId());
                Assert.False(ctrl.Runtime.IsCoreRunning);
                Assert.False(ctrl.Store.LastRunning);
                Assert.Equal(
                    BackupManifestVerifier.ComputeExpectedForSnapshot(validated321.Data).ToToken(),
                    BackupManifestVerifier.ComputeFromStore(ctrl.Store).ManifestToken);
                Assert.Empty(ctrl.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);

                await ctrl.ShutdownAsync();
            }

            using (var ctrlRestart = new DartController(dirC, emptyBinC, proxyC))
            {
                await ctrlRestart.ReconcileStartupConsistencyAsync();
                Assert.Null(ctrlRestart.Store.ActiveSubId);
                Assert.Empty(ctrlRestart.Transactions.ListPending());
                Assert.Equal(RecoveryHealthState.Healthy, ctrlRestart.RecoverySummary.State);
                await ctrlRestart.ShutdownAsync();
            }
        }
    }

    [Fact]
    public async Task DeactivatedSubscriptions_DueAutoRefreshRawEditAndDelete_KeepInactiveAndCoreUndisturbed()
    {
        const string initialYamlA = """
            proxies:
              - { name: "SubA-Initial", type: socks5, server: 127.0.0.1, port: 2201 }
            """;
        const string refreshedYamlA = """
            proxies:
              - { name: "SubA-Refreshed-1", type: socks5, server: 127.0.0.1, port: 2211 }
              - { name: "SubA-Refreshed-2", type: socks5, server: 127.0.0.1, port: 2212 }
            """;
        const string initialYamlB = """
            proxies:
              - { name: "SubB-Initial", type: socks5, server: 127.0.0.1, port: 2202 }
            """;
        const string editedYamlB = """
            proxies:
              - { name: "SubB-Edited-01", type: socks5, server: 127.0.0.1, port: 2222 }
            """;

        var dir = Path.Combine(_tempDir, "xfeat-deact-refresh-raw-del");
        var emptyBin = Path.Combine(dir, "no-bin");
        var proxy = new MockSystemProxyBackend();
        await using var apiServer = new LoopbackMockClashApiServer();
        await using var subServer = new DelayedLoopbackHttpServer(refreshedYamlA);
        subServer.ReleaseResponse.TrySetResult();

        var (mixedPort, _) = AllocateTwoFreePorts();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var staleUpdatedAt = nowMs - 45 * 60_000L;

        using var ctrl = new DartController(dir, emptyBin, proxy);
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "en";
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.UseBuiltinRules = false;
            s.BlockQuic = false;
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiServer.Port;
        });

        var subA = ctrl.Store.SaveSubscription(CreateParsedTestSub(
            "sub-a", "Sub A", initialYamlA,
            url: $"http://127.0.0.1:{subServer.Port}/sub-a",
            autoUpdateMinutes: 30,
            updatedAt: staleUpdatedAt), makeActiveIfNone: true);
        var subB = ctrl.Store.SaveSubscription(CreateParsedTestSub(
            "sub-b", "Sub B", initialYamlB,
            updatedAt: nowMs), makeActiveIfNone: false);
        await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
        {
            Id = "local-only",
            Enabled = true,
            Node = new ProxyNode { Name = "Local-Only", Type = "socks5", Server = "127.0.0.1", Port = 2299 }
        });

        await ctrl.DeactivateSubscriptionAsync();
        Assert.Null(ctrl.Store.ActiveSubId);
        Assert.Equal(AppConstants.CustomOnlyProfileId, ctrl.GetEffectiveActiveProfileId());

        var startCount = 0;
        var stopCount = 0;
        var hotReloadCount = 0;
        BuiltCoreConfig? lastBuilt = null;
        ctrl.Runtime.StartCoreTestHook = (prep, _) =>
        {
            Interlocked.Increment(ref startCount);
            lastBuilt = prep.Built;
            ctrl.Runtime.ForceCoreRunningForTest = true;
            return Task.CompletedTask;
        };
        ctrl.Runtime.StopCoreTestHook = () =>
        {
            Interlocked.Increment(ref stopCount);
            ctrl.Runtime.ForceCoreRunningForTest = false;
            return Task.CompletedTask;
        };
        ctrl.HotReloadTestHook = (_, _, built, _) =>
        {
            Interlocked.Increment(ref hotReloadCount);
            lastBuilt = built;
            return Task.FromResult(true);
        };

        // Start mock core on pure local nodes
        await ctrl.StartCoreAsync();
        Assert.True(ctrl.Runtime.IsCoreRunning);
        Assert.Equal(1, Volatile.Read(ref startCount));
        Assert.Equal(0, Volatile.Read(ref hotReloadCount));
        Assert.Equal(0, Volatile.Read(ref stopCount));
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
        Assert.NotNull(lastBuilt);
        Assert.Contains("Local-Only", lastBuilt!.Yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SubA-Initial", lastBuilt.Yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SubB-Initial", lastBuilt.Yaml, StringComparison.Ordinal);

        // 1. Due auto-update detection + RefreshSubscriptionAsync updates sub-a on disk without activating or reloading core
        var (dueSubs, dueCrs) = ctrl.Store.GetDueAutoUpdateTargets(nowMs);
        Assert.Equal("sub-a", Assert.Single(dueSubs).Id);
        Assert.Empty(dueCrs);

        var summary = await ctrl.RefreshSubscriptionAsync(subA.Id);
        Assert.True(subServer.RequestReceived.Task.IsCompleted);
        Assert.True(summary.Changed);
        Assert.Equal(2, summary.NodesAfter);
        Assert.Null(ctrl.Store.ActiveSubId);
        Assert.Equal(AppConstants.CustomOnlyProfileId, ctrl.GetEffectiveActiveProfileId());
        Assert.Equal(1, Volatile.Read(ref startCount));
        Assert.Equal(0, Volatile.Read(ref hotReloadCount));
        Assert.Equal(0, Volatile.Read(ref stopCount));
        Assert.Equal(1, ctrl.Runtime.StartCallCount);
        Assert.Equal(0, ctrl.Runtime.HotReloadCallCount);
        Assert.Equal(0, ctrl.Runtime.StopCallCount);
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
        Assert.False(ctrl.HasUnappliedChanges);

        var diskSubA = new AppStore(dir).GetSubscription(subA.Id, includeRaw: true);
        Assert.NotNull(diskSubA);
        Assert.Equal(["SubA-Refreshed-1", "SubA-Refreshed-2"], diskSubA!.Nodes.Select(static n => n.Name).ToList());
        Assert.Contains("SubA-Refreshed-1", diskSubA.Raw ?? "", StringComparison.Ordinal);
        Assert.Empty(ctrl.Store.GetDueAutoUpdateTargets(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Subscriptions);

        // 2. SaveRawSubscriptionContentAsync on inactive sub-b persists without activating or restarting core
        var savedB = await ctrl.SaveRawSubscriptionContentAsync(subB.Id, editedYamlB);
        Assert.Equal(["SubB-Edited-01"], savedB.Nodes.Select(static n => n.Name).ToList());
        Assert.Null(ctrl.Store.ActiveSubId);
        Assert.Equal(AppConstants.CustomOnlyProfileId, ctrl.GetEffectiveActiveProfileId());
        Assert.Equal(1, Volatile.Read(ref startCount));
        Assert.Equal(0, Volatile.Read(ref hotReloadCount));
        Assert.Equal(0, Volatile.Read(ref stopCount));
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
        Assert.False(ctrl.HasUnappliedChanges);

        var diskSubB = new AppStore(dir).GetSubscription(subB.Id, includeRaw: true);
        Assert.NotNull(diskSubB);
        Assert.Equal(["SubB-Edited-01"], diskSubB!.Nodes.Select(static n => n.Name).ToList());
        Assert.Contains("SubB-Edited-01", diskSubB.Raw ?? "", StringComparison.Ordinal);

        // 3. RemoveSubscriptionAsync(sub-a) removes sub-a without activating sub-b or disrupting running local-node core
        Assert.True(await ctrl.RemoveSubscriptionAsync(subA.Id));
        Assert.Null(ctrl.Store.ActiveSubId);
        Assert.Equal(AppConstants.CustomOnlyProfileId, ctrl.GetEffectiveActiveProfileId());
        Assert.Null(ctrl.Store.GetSubscriptionMetadata(subA.Id));
        Assert.Equal(subB.Id, Assert.Single(ctrl.Store.ListSubscriptions()).Id);
        Assert.True(ctrl.Runtime.IsCoreRunning);
        Assert.Equal(1, Volatile.Read(ref startCount));
        Assert.Equal(0, Volatile.Read(ref hotReloadCount));
        Assert.Equal(0, Volatile.Read(ref stopCount));
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
        Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);

        var diskAfterDel = new AppStore(dir);
        Assert.Null(diskAfterDel.ActiveSubId);
        Assert.Equal(subB.Id, Assert.Single(diskAfterDel.ListSubscriptions()).Id);

        await ctrl.ShutdownAsync();
    }

    [Fact]
    public async Task LocalNodeTakeover_SubscriptionSwitchAndRoutingRules_PersistAcrossCoreRestart()
    {
        const string subAYaml = """
            proxies:
              - { name: "SubA-HK-01", type: socks5, server: 127.0.0.1, port: 3101 }
              - { name: "SubA-US-01", type: socks5, server: 127.0.0.1, port: 3102 }
            proxy-groups:
              - { name: "✈️ AirportA", type: select, proxies: ["SubA-HK-01", "SubA-US-01"] }
              - { name: "🤖 AI-A", type: select, proxies: ["SubA-US-01"] }
              - { name: "🎯 DirectA", type: select, proxies: ["DIRECT", "✈️ AirportA"] }
              - { name: "🛑 RejectA", type: select, proxies: ["REJECT", "DIRECT"] }
            rules:
              - DOMAIN-SUFFIX,direct-a.example,DIRECT
              - DOMAIN-SUFFIX,direct-group-a.example,🎯 DirectA
              - DOMAIN-SUFFIX,reject-a.example,REJECT
              - DOMAIN-SUFFIX,reject-group-a.example,🛑 RejectA
              - DOMAIN-SUFFIX,ai-a.example,🤖 AI-A
              - MATCH,✈️ AirportA
            """;
        const string subBYaml = """
            proxies:
              - { name: "SubB-JP-01", type: socks5, server: 127.0.0.1, port: 3201 }
              - { name: "SubB-SG-01", type: socks5, server: 127.0.0.1, port: 3202 }
            proxy-groups:
              - { name: "✈️ AirportB", type: select, proxies: ["SubB-JP-01", "SubB-SG-01"] }
              - { name: "🎬 Media-B", type: select, proxies: ["SubB-SG-01"] }
              - { name: "🎯 DirectB", type: select, proxies: ["DIRECT", "✈️ AirportB"] }
              - { name: "🛑 RejectB", type: select, proxies: ["REJECT", "DIRECT"] }
            rules:
              - DOMAIN-SUFFIX,direct-b.example,DIRECT
              - DOMAIN-SUFFIX,direct-group-b.example,🎯 DirectB
              - DOMAIN-SUFFIX,reject-b.example,REJECT
              - DOMAIN-SUFFIX,reject-group-b.example,🛑 RejectB
              - DOMAIN-SUFFIX,media-b.example,🎬 Media-B
              - MATCH,✈️ AirportB
            """;

        var dir = Path.Combine(_tempDir, "xfeat-takeover-switch-restart");
        var emptyBin = Path.Combine(dir, "no-bin");
        var proxy = new MockSystemProxyBackend();
        await using var apiServer = new LoopbackMockClashApiServer();
        var (mixedPort, _) = AllocateTwoFreePorts();

        static void AssertProxyGroupStartsWith(string yaml, string expectedFirstMember)
        {
            var inProxyGroup = false;
            var inProxies = false;
            foreach (var rawLine in yaml.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                var trimmed = line.Trim();
                if (!inProxyGroup)
                {
                    if (trimmed.StartsWith("- name:", StringComparison.Ordinal) &&
                        trimmed.Contains(AppConstants.ProxyGroup, StringComparison.Ordinal))
                        inProxyGroup = true;
                    continue;
                }
                if (trimmed.StartsWith("- name:", StringComparison.Ordinal)) break;
                if (!inProxies)
                {
                    if (trimmed == "proxies:") inProxies = true;
                    continue;
                }
                if (trimmed.StartsWith("- ", StringComparison.Ordinal))
                {
                    var first = trimmed[2..].Trim().Trim('\'', '"');
                    Assert.Equal(expectedFirstMember, first);
                    return;
                }
            }
            Assert.Fail($"Proxy group '{AppConstants.ProxyGroup}' proxies list not found in generated YAML.");
        }

        string subAId;
        string subBId;
        using (var ctrl = new DartController(dir, emptyBin, proxy))
        {
            ctrl.Store.UpdateSettings(s =>
            {
                s.Language = "en";
                s.EnableTun = false;
                s.AutoSetSystemProxy = false;
                s.UseBuiltinRules = false;
                s.BlockQuic = false;
                s.MixedPort = mixedPort;
                s.ClashApiPort = apiServer.Port;
            });

            var subA = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-a", "Airport A", subAYaml), makeActiveIfNone: true);
            var subB = ctrl.Store.SaveSubscription(CreateParsedTestSub("sub-b", "Airport B", subBYaml), makeActiveIfNone: false);
            (subAId, subBId) = (subA.Id, subB.Id);

            await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
            {
                Id = "local-exit",
                Enabled = true,
                Node = new ProxyNode { Name = "Local-Exit", Type = "socks5", Server = "127.0.0.1", Port = 3301 }
            });
            await ctrl.SaveLocalRuleAsync(new LocalRuleRecord
            {
                Id = "lr-direct",
                Name = "Local Direct",
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = "direct",
                Values = ["local-direct.example"],
                Enabled = true
            });
            await ctrl.SaveLocalRuleAsync(new LocalRuleRecord
            {
                Id = "lr-reject",
                Name = "Local Reject",
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = "reject",
                Values = ["local-reject.example"],
                Enabled = true
            });
            await ctrl.SelectNodeAsync(AppConstants.SmartGroup);

            BuiltCoreConfig? lastBuilt = null;
            var hotReloads = 0;
            ctrl.Runtime.StartCoreTestHook = (prep, _) =>
            {
                lastBuilt = prep.Built;
                ctrl.Runtime.ForceCoreRunningForTest = true;
                return Task.CompletedTask;
            };
            ctrl.Runtime.StopCoreTestHook = () =>
            {
                ctrl.Runtime.ForceCoreRunningForTest = false;
                return Task.CompletedTask;
            };
            ctrl.HotReloadTestHook = (_, _, built, _) =>
            {
                hotReloads++;
                lastBuilt = built;
                return Task.FromResult(true);
            };

            // 1. Start on sub-a with Smart: no takeover yet, airport policy groups route directly
            await ctrl.StartCoreAsync();
            Assert.Equal(subAId, ctrl.Store.ActiveSubId);
            Assert.NotNull(lastBuilt);
            Assert.False(lastBuilt!.LocalNodeTakeover);
            Assert.False(ctrl.IsLocalNodeTakeoverActive());
            Assert.Contains("DOMAIN-SUFFIX,ai-a.example,🤖 AI-A", lastBuilt.Rules);
            Assert.Contains("MATCH,✈️ AirportA", lastBuilt.Rules);
            Assert.Equal(0, hotReloads);

            // 2. Select "Local-Exit" -> LocalNodeTakeover activates while preserving DIRECT & REJECT rules
            await ctrl.SelectNodeAsync("Local-Exit");
            Assert.Equal(1, hotReloads);
            Assert.Equal("Local-Exit", ctrl.Store.SelectedNode);
            Assert.True(ctrl.IsLocalNodeTakeoverActive());
            Assert.True(lastBuilt.LocalNodeTakeover);
            AssertProxyGroupStartsWith(lastBuilt.Yaml, "Local-Exit");
            Assert.Contains("DOMAIN-SUFFIX,local-direct.example,DIRECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,local-reject.example,REJECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,direct-a.example,DIRECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,direct-group-a.example,DIRECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,reject-a.example,REJECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,reject-group-a.example,REJECT", lastBuilt.Rules);
            Assert.Contains($"DOMAIN-SUFFIX,ai-a.example,{AppConstants.ProxyGroup}", lastBuilt.Rules);
            Assert.Contains($"MATCH,{AppConstants.ProxyGroup}", lastBuilt.Rules);

            // 3. Switch active subscription to sub-b -> preserves Local-Exit takeover & applies sub-b routing rules
            await ctrl.ActivateSubscriptionAsync(subBId);
            Assert.Equal(2, hotReloads);
            Assert.Equal(subBId, ctrl.Store.ActiveSubId);
            Assert.Equal("Local-Exit", ctrl.Store.SelectedNode);
            Assert.True(ctrl.IsLocalNodeTakeoverActive());
            Assert.True(lastBuilt.LocalNodeTakeover);
            Assert.Empty(ctrl.Transactions.ListPending());
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
            AssertProxyGroupStartsWith(lastBuilt.Yaml, "Local-Exit");
            Assert.Contains("DOMAIN-SUFFIX,local-direct.example,DIRECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,local-reject.example,REJECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,direct-b.example,DIRECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,direct-group-b.example,DIRECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,reject-b.example,REJECT", lastBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,reject-group-b.example,REJECT", lastBuilt.Rules);
            Assert.Contains($"DOMAIN-SUFFIX,media-b.example,{AppConstants.ProxyGroup}", lastBuilt.Rules);
            Assert.Contains($"MATCH,{AppConstants.ProxyGroup}", lastBuilt.Rules);
            Assert.DoesNotContain("ai-a.example", lastBuilt.Yaml, StringComparison.Ordinal);
            Assert.DoesNotContain("SubA-HK-01", lastBuilt.Yaml, StringComparison.Ordinal);
            Assert.Contains("SubB-JP-01", lastBuilt.Yaml, StringComparison.Ordinal);

            await ctrl.ShutdownAsync();
        }

        // 4. Fresh controller restart + ReconcileStartupConsistencyAsync + StartCoreAsync preserves takeover & sub-b routing
        using (var ctrlRestart = new DartController(dir, emptyBin, proxy))
        {
            await ctrlRestart.ReconcileStartupConsistencyAsync();
            Assert.Equal(subBId, ctrlRestart.Store.ActiveSubId);
            Assert.Equal("Local-Exit", ctrlRestart.Store.SelectedNode);
            Assert.True(ctrlRestart.IsLocalNodeTakeoverActive());
            Assert.Equal(RecoveryHealthState.Healthy, ctrlRestart.RecoverySummary.State);

            BuiltCoreConfig? restartedBuilt = null;
            ctrlRestart.Runtime.StartCoreTestHook = (prep, _) =>
            {
                restartedBuilt = prep.Built;
                ctrlRestart.Runtime.ForceCoreRunningForTest = true;
                return Task.CompletedTask;
            };
            ctrlRestart.Runtime.StopCoreTestHook = () =>
            {
                ctrlRestart.Runtime.ForceCoreRunningForTest = false;
                return Task.CompletedTask;
            };

            await ctrlRestart.StartCoreAsync();
            Assert.True(ctrlRestart.Runtime.IsCoreRunning);
            Assert.Equal(subBId, ctrlRestart.Store.ActiveSubId);
            Assert.Equal("Local-Exit", ctrlRestart.Store.SelectedNode);
            Assert.True(ctrlRestart.IsLocalNodeTakeoverActive());
            Assert.Equal(RuntimeConsistencyState.Synced, ctrlRestart.ConsistencyState);
            Assert.Equal(RecoveryHealthState.Healthy, ctrlRestart.RecoverySummary.State);
            Assert.NotNull(restartedBuilt);
            Assert.True(restartedBuilt!.LocalNodeTakeover);
            AssertProxyGroupStartsWith(restartedBuilt.Yaml, "Local-Exit");
            Assert.Contains("DOMAIN-SUFFIX,local-direct.example,DIRECT", restartedBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,local-reject.example,REJECT", restartedBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,direct-b.example,DIRECT", restartedBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,direct-group-b.example,DIRECT", restartedBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,reject-b.example,REJECT", restartedBuilt.Rules);
            Assert.Contains("DOMAIN-SUFFIX,reject-group-b.example,REJECT", restartedBuilt.Rules);
            Assert.Contains($"DOMAIN-SUFFIX,media-b.example,{AppConstants.ProxyGroup}", restartedBuilt.Rules);
            Assert.Contains($"MATCH,{AppConstants.ProxyGroup}", restartedBuilt.Rules);
            Assert.DoesNotContain("ai-a.example", restartedBuilt.Yaml, StringComparison.Ordinal);

            await ctrlRestart.ShutdownAsync();
        }
    }
}
