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

public sealed partial class ComprehensiveAuditRegressionTests : IDisposable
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
        Assert.True(ShareLinkParser.TryParseSingleLink("\uFEFFhy2://mysecret@hy.example.com?sni=hy.example.com#HY2Default", out var hy2, out _));
        Assert.NotNull(hy2);
        Assert.Equal(443, hy2!.Port);

        var legacyBody = Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-256-gcm:pass@ss.example.com:8388"));
        Assert.True(ShareLinkParser.TryParseSingleLink($"ss://{legacyBody}?plugin=v2ray-plugin%3Bmode%3Dwebsocket%3Btls#LegacyPlugin", out var legacySs, out _));
        Assert.NotNull(legacySs);
        Assert.Equal("v2ray-plugin", legacySs!.Plugin);
        Assert.NotNull(legacySs.PluginOpts);
        Assert.True(legacySs.PluginOpts!.TryGetValue("tls", out var tlsEl) && tlsEl.ValueKind == JsonValueKind.True);

        // 3. Shorthand host:port parser must reject bare IPv6 and pure-digit non-dotted hosts
        Assert.False(ShareLinkParser.TryParseSingleLink("2001:db8::1", out var badIpv6, out _));
        Assert.Null(badIpv6);
        Assert.False(ShareLinkParser.TryParseSingleLink("123456:443", out var badDigits, out _));
        Assert.Null(badDigits);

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

            var crsTgtEdit = ctrlC3.Store.GetCustomRuleSet(crsTgt.Id)!;
            crsTgtEdit.Target = "direct";
            ctrlC3.Store.SaveCustomRuleSet(crsTgtEdit);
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
    public async Task ConnectionSnapshotService_GetSummaryAsync_ReusesFreshFullSnapshotAndAvoidsStateMutation()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int summaryHits = 0, fullHits = 0;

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
                    using (var stream = client.GetStream())
                    {
                        var (reqLine, _) = await ReadHttpRequestAsync(stream, serverCts.Token);
                        if (reqLine == null) return;
                        if (reqLine.StartsWith("GET /fletch/connections/summary ", StringComparison.Ordinal))
                        {
                            var hit = Interlocked.Increment(ref summaryHits);
                            var body = hit == 1
                                ? """{"uploadTotal":12000,"downloadTotal":53000,"activeConnections":7}"""
                                : """{"uploadTotal":15000,"downloadTotal":60000,"activeConnections":9}""";
                            await WriteHttpJsonResponseAsync(client, stream, 200, "OK", body, serverCts.Token);
                        }
                        else if (reqLine.StartsWith("GET /connections ", StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref fullHits);
                            var body = """
                                {
                                  "uploadTotal": 13500,
                                  "downloadTotal": 55500,
                                  "connections": [
                                    {"id":"c1","start":"2026-01-01T00:00:00Z","upload":100,"download":200,"rule":"MATCH","chains":["DIRECT"],"metadata":{"host":"a.example.com","destinationPort":"443","network":"tcp"}},
                                    {"id":"c2","start":"2026-01-01T00:00:01Z","upload":300,"download":400,"rule":"MATCH","chains":["DIRECT"],"metadata":{"host":"b.example.com","destinationPort":"443","network":"tcp"}}
                                  ]
                                }
                                """;
                            await WriteHttpJsonResponseAsync(client, stream, 200, "OK", body, serverCts.Token);
                        }
                        else
                        {
                            await WriteHttpJsonResponseAsync(client, stream, 404, "Not Found", """{"message":"not found"}""", serverCts.Token);
                        }
                    }
                });
            }
        });

        try
        {
            using var api = new ClashApiClient();
            api.Configure(port, "");
            var conns = new ConnectionSnapshotService(api);

            // 1. Cold summary call hits /fletch/connections/summary, syncs session totals, and does not mutate snapshot state
            var sum1 = await conns.GetSummaryAsync();
            Assert.Equal(7, sum1.TotalConnections);
            Assert.Equal(12000L, sum1.Up);
            Assert.Equal(53000L, sum1.Down);
            Assert.Equal((12000L, 53000L), api.SessionTrafficTotals);
            Assert.True(api.LastSessionTrafficSyncMs > 0);
            Assert.Equal(1, Volatile.Read(ref summaryHits));
            Assert.Equal(0, Volatile.Read(ref fullHits));
            Assert.Null(conns.LastSnapshot);
            Assert.Equal(0, conns.TrackedActiveCountForTest);
            Assert.Equal(0, conns.ClosedCountForTest);

            // 2. Second summary call within 450ms uses summary cache without hitting server
            var sumCached = await conns.GetSummaryAsync();
            Assert.Equal(7, sumCached.TotalConnections);
            Assert.Equal(1, Volatile.Read(ref summaryHits));

            // 3. Full snapshot call still fetches /connections because GetSummaryAsync did not populate _cached
            var fullSnap = await conns.GetSnapshotAsync();
            Assert.Equal(1, Volatile.Read(ref fullHits));
            Assert.Equal(2, fullSnap.TotalConnections);
            Assert.Equal(2, fullSnap.Rows.Count);
            Assert.Same(fullSnap, conns.LastSnapshot);
            Assert.Equal(2, conns.TrackedActiveCountForTest);

            // 4. Summary call while full snapshot cache is fresh reuses it without hitting /fletch/connections/summary
            var sumFromFull = await conns.GetSummaryAsync();
            Assert.Equal(2, sumFromFull.TotalConnections);
            Assert.Equal(13500L, sumFromFull.Up);
            Assert.Equal(55500L, sumFromFull.Down);
            Assert.Equal(1, Volatile.Read(ref summaryHits));
            Assert.Equal(1, Volatile.Read(ref fullHits));

            // 5. After Invalidate(), summary call fetches fresh summary without mutating _active, _closedRing, or _lastSnapshot
            conns.Invalidate();
            var sumAfterInv = await conns.GetSummaryAsync();
            Assert.Equal(9, sumAfterInv.TotalConnections);
            Assert.Equal(15000L, sumAfterInv.Up);
            Assert.Equal(60000L, sumAfterInv.Down);
            Assert.Equal(2, Volatile.Read(ref summaryHits));
            Assert.Same(fullSnap, conns.LastSnapshot);
            Assert.Equal(2, conns.TrackedActiveCountForTest);
            Assert.Equal(0, conns.ClosedCountForTest);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task ConnectionSnapshotService_GetSummaryAsync_RejectsStaleInflightAcrossResetEpoch()
    {
        await using var server = new DelayedLoopbackHttpServer("""{"uploadTotal":99999,"downloadTotal":88888,"activeConnections":42}""");
        using var api = new ClashApiClient();
        api.Configure(server.Port, "");
        var conns = new ConnectionSnapshotService(api);

        var inflightTask = conns.GetSummaryAsync();
        await server.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        conns.ResetSession();
        api.ResetSessionTraffic();
        server.ReleaseResponse.TrySetResult();

        var stale = await inflightTask;
        Assert.Equal(0, stale.TotalConnections);
        Assert.Equal(0L, stale.Up);
        Assert.Equal(0L, stale.Down);
        Assert.Equal((0L, 0L), api.SessionTrafficTotals);
        Assert.Null(conns.LastSnapshot);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(501)]
    public async Task ClashApiClient_GetConnectionsSummaryAsync_CachesUnsupportedAndFallsBackToStreaming(int unsupportedStatus)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int summaryHits = 0, fullHits = 0;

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
                    using (var stream = client.GetStream())
                    {
                        var (reqLine, _) = await ReadHttpRequestAsync(stream, serverCts.Token);
                        if (reqLine == null) return;
                        if (reqLine.StartsWith("GET /fletch/connections/summary ", StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref summaryHits);
                            var reason = unsupportedStatus == 501 ? "Not Implemented" : "Not Found";
                            await WriteHttpJsonResponseAsync(client, stream, unsupportedStatus, reason, """{"message":"unsupported"}""", serverCts.Token);
                        }
                        else if (reqLine.StartsWith("GET /connections ", StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref fullHits);
                            var body = """
                                {
                                  "uploadTotal": 44000,
                                  "downloadTotal": 88000,
                                  "connections": [
                                    {"id":"1","metadata":{"host":"one.example","destinationIP":"1.1.1.1","destinationPort":"443","network":"tcp"},"chains":["PROXY","Node-A"]},
                                    {"id":"2","metadata":{"host":"two.example","destinationIP":"8.8.8.8","destinationPort":"443","network":"udp"},"chains":["DIRECT"]},
                                    {"id":"3","metadata":{"host":"three.example","destinationIP":"9.9.9.9","destinationPort":"80","network":"tcp"},"chains":["PROXY"]}
                                  ]
                                }
                                """;
                            await WriteHttpJsonResponseAsync(client, stream, 200, "OK", body, serverCts.Token);
                        }
                    }
                });
            }
        });

        try
        {
            using var api = new ClashApiClient();
            api.Configure(port, "");
            Assert.False(api.IsConnectionsSummaryUnsupportedForTest);

            // First call detects 404/501, caches unsupported flag, and falls back to streaming GET /connections
            var res1 = await api.GetConnectionsSummaryAsync();
            Assert.NotNull(res1);
            Assert.True(api.IsConnectionsSummaryUnsupportedForTest);
            Assert.Equal(44000L, res1!.UploadTotal);
            Assert.Equal(88000L, res1.DownloadTotal);
            Assert.Equal(3, res1.ActiveConnections);
            Assert.Equal(1, Volatile.Read(ref summaryHits));
            Assert.Equal(1, Volatile.Read(ref fullHits));

            // Second call skips /fletch/connections/summary and goes directly to /connections
            var res2 = await api.GetConnectionsSummaryAsync();
            Assert.NotNull(res2);
            Assert.Equal(3, res2!.ActiveConnections);
            Assert.Equal(1, Volatile.Read(ref summaryHits));
            Assert.Equal(2, Volatile.Read(ref fullHits));

            // ResetSessionTraffic clears the unsupported cache
            api.ResetSessionTraffic();
            Assert.False(api.IsConnectionsSummaryUnsupportedForTest);

            // Configure also clears the unsupported cache after re-detecting
            _ = await api.GetConnectionsSummaryAsync();
            Assert.True(api.IsConnectionsSummaryUnsupportedForTest);
            Assert.Equal(2, Volatile.Read(ref summaryHits));
            api.Configure(port, "");
            Assert.False(api.IsConnectionsSummaryUnsupportedForTest);

            // Direct streaming parser test with tiny 17-byte chunks and null connections array
            var nullPayload = Encoding.UTF8.GetBytes("""{"uploadTotal":"1234","downloadTotal":5678,"connections":null}""");
            await using var chunkedStream = new ChunkedReadStream(nullPayload, chunkSize: 17);
            var parsedNull = await ClashApiClient.ParseConnectionsSummaryStreamAsync(chunkedStream);
            Assert.NotNull(parsedNull);
            Assert.Equal(1234L, parsedNull!.UploadTotal);
            Assert.Equal(5678L, parsedNull.DownloadTotal);
            Assert.Equal(0, parsedNull.ActiveConnections);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    private sealed class ChunkedReadStream(byte[] data, int chunkSize) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, chunkSize), data.Length - _pos);
            if (n <= 0) return 0;
            Buffer.BlockCopy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - _pos);
            if (n <= 0) return ValueTask.FromResult(0);
            data.AsSpan(_pos, n).CopyTo(buffer.Span);
            _pos += n;
            return ValueTask.FromResult(n);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

}
