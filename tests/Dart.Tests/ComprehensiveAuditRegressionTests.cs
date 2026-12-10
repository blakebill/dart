using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Storage;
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
}
