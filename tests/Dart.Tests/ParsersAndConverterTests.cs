using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Smart;
using Dart.Core.Storage;
using Xunit;

namespace Dart.Tests;

public sealed class ParsersAndConverterTests : IDisposable
{
    private readonly string _tempDir;

    public ParsersAndConverterTests()
    {
        _tempDir = Path.Combine(AppContext.BaseDirectory, "test-core-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void ShareLinkParser_ParsesAllSupportedProtocols()
    {
        var vmessJson = """{"v":"2","ps":"HK VMess","add":"hk.example.com","port":"443","id":"11111111-2222-3333-4444-555555555555","aid":"0","scy":"auto","net":"ws","host":"cdn.example.com","path":"/ws","tls":"tls","sni":"sni.example.com"}""";
        var vmessLink = "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(vmessJson));
        var vlessLink = "vless://11111111-2222-3333-4444-555555555555@jp.example.com:443?security=reality&sni=www.microsoft.com&fp=chrome&pbk=PUBKEY123&sid=abcd&type=tcp&flow=xtls-rprx-vision#JP%20VLESS";
        var trojanLink = "trojan://secretpass@sg.example.com:8443?sni=sg.example.com&type=grpc&serviceName=grpc-svc&allowInsecure=1#SG%20Trojan";
        var ssCred = Convert.ToBase64String(Encoding.UTF8.GetBytes("2022-blake3-aes-128-gcm:mykey"));
        var ssLink = $"ss://{ssCred}@us.example.com:8388?plugin=obfs-local%3Bobfs%3Dtls%3Bobfs-host%3Dbing.com#US%20SS";
        var hy2Link = "hy2://hypass@de.example.com:443?sni=de.example.com&obfs=salamander&obfs-password=obfspw&insecure=1#DE%20Hy2";
        var tuicLink = "tuic://11111111-2222-3333-4444-555555555555:tuicpass@kr.example.com:443?congestion_control=bbr&udp_relay_mode=quic&sni=kr.example.com#KR%20TUIC";
        var anytlsLink = "anytls://anypass@uk.example.com:443?sni=uk.example.com&fp=firefox#UK%20AnyTLS";

        var combined = string.Join('\n', [vmessLink, vlessLink, trojanLink, ssLink, hy2Link, tuicLink, anytlsLink]);
        var b64Payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(combined));

        var parsed = SubscriptionService.ParseContent(b64Payload);
        Assert.Equal("links", parsed.Format);
        Assert.Equal(7, parsed.Nodes.Count);

        Assert.Equal("vmess", parsed.Nodes[0].Type);
        Assert.Equal("/ws", parsed.Nodes[0].WsOpts?.Path);
        Assert.True(parsed.Nodes[0].Tls);

        Assert.Equal("vless", parsed.Nodes[1].Type);
        Assert.Equal("PUBKEY123", parsed.Nodes[1].Reality?.PublicKey);
        Assert.Equal("xtls-rprx-vision", parsed.Nodes[1].Flow);

        Assert.Equal("trojan", parsed.Nodes[2].Type);
        Assert.Equal("grpc-svc", parsed.Nodes[2].GrpcOpts?.ServiceName);
        Assert.True(parsed.Nodes[2].SkipCertVerify);

        Assert.Equal("ss", parsed.Nodes[3].Type);
        Assert.Equal("obfs", parsed.Nodes[3].Plugin);

        Assert.Equal("hysteria2", parsed.Nodes[4].Type);
        Assert.Equal("salamander", parsed.Nodes[4].Obfs);

        Assert.Equal("tuic", parsed.Nodes[5].Type);
        Assert.Equal("quic", parsed.Nodes[5].UdpRelayMode);

        Assert.Equal("anytls", parsed.Nodes[6].Type);
        Assert.Equal("firefox", parsed.Nodes[6].ClientFingerprint);
    }

    [Fact]
    public void NodeRegionDetector_DetectsFlagAliasTokenAndCcTld()
    {
        Assert.Equal("HK", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "🇭🇰 Node 01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("JP", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "东京 IEPL 专线", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("GB", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "IPLC-UK01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("SG", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "Relay Line", Server = "edge.example.sg", Port = 443 }));
        Assert.Equal("ZZ", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "Mystery Line", Server = "198.51.100.2", Port = 443 }));

        // Mainland China iOS flag substitution (🇨🇳 used for Taiwan / Hong Kong / Macau) & ISO alpha-3 variants
        Assert.Equal("TW", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "🇨🇳 TWN 01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("TW", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "🇨🇳 Twn-02", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("TW", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "🇨🇳 台湾 IEPL 01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("TW", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "🇨🇳 中国台湾 03", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("TW", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "🇨🇳 臺北 HiNet 01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("TW", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "🇨🇳 TW 01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("TW", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "🇨🇳 tw-03", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("TW", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "TWN CN2 01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("HK", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "🇨🇳 HKG 01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("HK", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "🇨🇳→🇭🇰 广港 IEPL", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("MO", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "🇨🇳 澳门 01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("US", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "USA 12", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("DE", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "上海-法兰克福 IEPL", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("ZZ", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "CN2 GIA 01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("CN", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "🇨🇳 上海 回国 01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("CN", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "🇨🇳 01", Server = "1.2.3.4", Port = 443 }));
    }

    [Fact]
    public void PolicyGroupNormalizer_BreaksCyclesAndInfersRoutingModes()
    {
        var rawGroups = new List<PolicyGroup>
        {
            new() { Name = "GroupA", Type = "select", Members = ["GroupB", "HK 01"] },
            new() { Name = "GroupB", Type = "select", Members = ["GroupA"] },
            new() { Name = "DeadCycle1", Type = "select", Members = ["DeadCycle2"] },
            new() { Name = "DeadCycle2", Type = "select", Members = ["DeadCycle1"] },
            new() { Name = "🎯 全球直连", Type = "select", Members = ["DIRECT", "HK 01"] },
            new() { Name = "🛑 广告拦截", Type = "select", Members = ["REJECT", "DIRECT"] },
            new() { Name = "🚀 节点选择", Type = "select", Members = ["🚀 Proxy", "HK 01"] }
        };

        var normalized = PolicyGroupNormalizer.NormalizePolicyGroups(rawGroups, ["HK 01"], []);
        Assert.Equal(4, normalized.Count);
        Assert.Equal("source", PolicyGroupNormalizer.InferRuleGroupMode(normalized[0]));
        Assert.Equal("direct", PolicyGroupNormalizer.InferRuleGroupMode(normalized[1]));
        Assert.Equal("reject", PolicyGroupNormalizer.InferRuleGroupMode(normalized[2]));

        var effDefault = CoreConfigBuilder.BuildEffectiveOverrides(normalized, null);
        Assert.Equal("direct", effDefault["🎯 全球直连"]);
        Assert.Equal("reject", effDefault["🛑 广告拦截"]);

        // Explicit user choice "source" overrides inferred "direct"
        var effUser = CoreConfigBuilder.BuildEffectiveOverrides(normalized, new Dictionary<string, string>
        {
            ["🎯 全球直连"] = "source"
        });
        Assert.Equal("source", effUser["🎯 全球直连"]);
    }

    [Fact]
    public void ProxyProviderValidator_BlocksPathTraversalAndInvalidUrls()
    {
        Assert.Null(ProxyProviderValidator.SafeProviderPath("../secret.yaml"));
        Assert.Null(ProxyProviderValidator.SafeProviderPath(@"C:\Windows\win.ini"));
        Assert.Null(ProxyProviderValidator.SafeProviderPath("sub:ads.yaml"));
        Assert.Equal("providers/sub.yaml", ProxyProviderValidator.SafeProviderPath(@"providers\.\sub.yaml"));

        using var doc = JsonDocument.Parse("""
            {
              "good": { "type": "http", "url": "https://example.com/p.yaml", "path": "../bad.yaml" },
              "badFile": { "type": "file", "path": "../escape.yaml" }
            }
            """);
        var raw = new Dictionary<string, Dictionary<string, JsonElement>>();
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            var inner = new Dictionary<string, JsonElement>();
            foreach (var f in p.Value.EnumerateObject())
                inner[f.Name] = f.Value.Clone();
            raw[p.Name] = inner;
        }

        var valid = ProxyProviderValidator.NormalizeProxyProviders(raw);
        Assert.Single(valid);
        Assert.True(valid.ContainsKey("good"));
        Assert.False(valid["good"].ContainsKey("path"));
    }

    [Fact]
    public void CoreConfigBuilder_PreservesLogicalRulesInferredGroupsAndDnsStrategy()
    {
        const string sourceYaml = """
            proxies:
              - name: HK 01
                type: ss
                server: hk.example.com
                port: 8388
                cipher: aes-256-gcm
                password: pass
              - name: JP 01
                type: vless
                server: jp.example.com
                port: 443
                uuid: 11111111-2222-3333-4444-555555555555
                tls: true
            proxy-groups:
              - name: Streaming
                type: select
                proxies:
                  - HK 01
                  - DIRECT
              - name: 🎯 全球直连
                type: select
                proxies:
                  - DIRECT
                  - HK 01
              - name: 🛑 广告拦截
                type: select
                proxies:
                  - REJECT
                  - DIRECT
            rules:
              - AND,((NETWORK,UDP),(DST-PORT,443)),🛑 广告拦截
              - OR,((DOMAIN,bilibili.com),(DOMAIN-SUFFIX,qq.com)),🎯 全球直连
              - NOT,((GEOIP,CN)),Streaming
              - AND,((RULE-SET,missing_provider),(NETWORK,TCP)),Streaming
              - DOMAIN-SUFFIX,netflix.com,Streaming
              - MATCH,Streaming
            """;

        var parsed = SubscriptionService.ParseContent(sourceYaml);
        var profile = new HydratedSubscription
        {
            Id = "sub-1",
            Name = "Test",
            Nodes = parsed.Nodes,
            PolicyGroups = parsed.PolicyGroups,
            ClashRules = parsed.ClashRules
        };

        var settings = new AppSettings
        {
            MixedPort = 7892,
            ClashApiPort = 9092,
            EnableTun = true,
            EnableDnsOverride = true,
            DnsStrategy = "ipv4_only",
            SmartMode = "latency",
            SmartRegions = ["JP"]
        };

        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = settings,
            Selected = AppConstants.SmartGroup,
            ClashApiSecret = "deadbeef0123456789abcdef01234567",
            KernelSmart = true,
            KernelSmartMode = true,
            HasGeoData = true,
            ExtraRules = ["PROCESS-NAME,Telegram.exe,🚀 Proxy"]
        });

        Assert.Contains("find-process-mode: strict", built.Yaml);
        Assert.Contains("ipv6: false", built.Yaml);
        Assert.Contains("AND,((NETWORK,UDP),(DST-PORT,443)),REJECT", built.Yaml);
        Assert.Contains("OR,((DOMAIN,bilibili.com),(DOMAIN-SUFFIX,qq.com)),DIRECT", built.Yaml);
        Assert.Contains("NOT,((GEOIP,CN)),Streaming", built.Yaml);
        Assert.DoesNotContain("missing_provider", built.Yaml);
    }

    [Fact]
    public async Task RealMihomoBinary_ValidatesAllGeneratedConfigsAndRunsLiveApiCleanly()
    {
        var store = new AppStore(_tempDir);
        store.UpdateSettings(s => s.CoreType = AppConstants.CoreTypeMihomo);
        using var core = new CoreManager(store);
        var binPath = core.ResolveBinaryPath();
        Assert.NotNull(binPath);
        Assert.True(File.Exists(binPath));
        Assert.True(core.EnsureAndCheckGeoData());

        var (kSmart, kSmartMode) = await core.ProbeKernelSmartCapabilityAsync();
        Assert.True(kSmart);

        var profile = new HydratedSubscription
        {
            Id = "live-sub",
            Name = "Live Test Profile",
            Format = "clash",
            Nodes =
            [
                new ProxyNode { Name = "HK Reality", Type = "vless", Server = "hk.example.com", Port = 443, Uuid = "11111111-2222-3333-4444-555555555555", Tls = true, Reality = new RealityOptions { PublicKey = "cHVibGlja2V5MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM", ShortId = "0123" } },
                new ProxyNode { Name = "SG SS", Type = "ss", Server = "sg.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "secret" }
            ],
            PolicyGroups =
            [
                new PolicyGroup { Name = "Streaming", Type = "select", Members = ["HK Reality", "SG SS"] },
                new PolicyGroup { Name = "🎯 全球直连", Type = "select", Members = ["DIRECT", "HK Reality"] },
                new PolicyGroup { Name = "🛑 广告拦截", Type = "select", Members = ["REJECT", "DIRECT"] }
            ],
            ClashRules =
            [
                "AND,((NETWORK,UDP),(DST-PORT,443)),🛑 广告拦截",
                "OR,((DOMAIN,baidu.com),(DOMAIN-SUFFIX,qq.com)),🎯 全球直连",
                "DOMAIN-SUFFIX,netflix.com,Streaming",
                "MATCH,🚀 Proxy"
            ]
        };

        // Validate every TUN x StrictRoute x IPv6 x BlockQuic x DNS Override x Strategy x Mode permutation via real mihomo.exe -t
        var scenarios = new (bool Tun, bool StrictRoute, bool Ipv6, bool BlockQuic, bool DnsOverride, string DnsStrategy, string Mode)[]
        {
            (false, true, false, true, false, "prefer_ipv4", "rule"),
            (true, true, false, true, false, "prefer_ipv4", "rule"),
            (true, false, false, true, false, "prefer_ipv4", "rule"),
            (true, true, true, true, false, "prefer_ipv4", "rule"),
            (true, false, true, false, true, "prefer_ipv4", "rule"),
            (true, true, false, true, true, "ipv4_only", "rule"),
            (false, true, true, true, true, "ipv6_only", "global"),
            (false, true, true, false, false, "prefer_ipv6", "direct"),
            (false, true, false, true, false, "prefer_ipv4", "block")
        };

        foreach (var sc in scenarios)
        {
            var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
            {
                Settings = new AppSettings
                {
                    CoreType = AppConstants.CoreTypeMihomo,
                    MixedPort = 17890,
                    ClashApiPort = 19090,
                    EnableTun = sc.Tun,
                    TunStrictRoute = sc.StrictRoute,
                    EnableIpv6 = sc.Ipv6,
                    BlockQuic = sc.BlockQuic,
                    EnableDnsOverride = sc.DnsOverride,
                    DnsStrategy = sc.DnsStrategy,
                    ClashMode = sc.Mode
                },
                Selected = AppConstants.SmartGroup,
                ClashApiSecret = "testsecret123456",
                KernelSmart = kSmart,
                KernelSmartMode = kSmartMode,
                HasGeoData = true,
                ExtraRules = ["PROCESS-NAME,chrome.exe,🚀 Proxy"]
            });

            var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
            Assert.True(ok, $"mihomo -t failed for Tun={sc.Tun}, Strict={sc.StrictRoute}, Ipv6={sc.Ipv6}, BlockQuic={sc.BlockQuic}, DnsOverride={sc.DnsOverride}, Strategy={sc.DnsStrategy}, Mode={sc.Mode}:\n{output}");
            Assert.DoesNotContain("level=warning", output, StringComparison.OrdinalIgnoreCase);
        }

        // End-to-end live DartController start/query/stop without touching Windows system proxy
        var liveDir = Path.Combine(_tempDir, "live-ctrl");
        using var ctrl = new DartController(liveDir);
        var mixedPort = GetFreeLoopbackPort();
        var apiPort = GetFreeLoopbackPort();
        ctrl.Store.UpdateSettings(s =>
        {
            s.CoreType = AppConstants.CoreTypeMihomo;
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiPort;
            s.AutoSetSystemProxy = false;
            s.EnableTun = false;
        });
        ctrl.Store.SaveSubscription(profile, makeActiveIfNone: true);

        await ctrl.StartCoreAsync();
        try
        {
            Assert.True(ctrl.Core.IsRunning);
            var st = await ctrl.GetRuntimeStatusAsync(queryAllGroups: false);
            Assert.True(st.Running);
            Assert.False(st.SystemProxyOn);

            var checkRes = await ctrl.Toolbox.CheckConfigAsync();
            Assert.True(checkRes.ValidationStatus == "pass", $"CheckConfigAsync failed: {checkRes.ValidationMessage}");

            var routeLan = await ctrl.Toolbox.InspectRouteAsync("192.168.1.1");
            Assert.Equal("DIRECT", routeLan.FinalOutbound);

            var routeQuic = await ctrl.Toolbox.InspectRouteAsync("https://netflix.com");
            Assert.Contains("Streaming", routeQuic.Chain);

            await ctrl.SetClashModeAsync("global");
            Assert.Equal("global", ctrl.Store.GetSettings().ClashMode);
            await ctrl.SetClashModeAsync("rule");
            Assert.Equal("rule", ctrl.Store.GetSettings().ClashMode);

            await ctrl.Api.CloseAllConnectionsAsync();
            Assert.True(await ctrl.Api.FlushDnsCacheAsync());
        }
        finally
        {
            await ctrl.ShutdownAsync();
        }
        Assert.False(ctrl.Core.IsRunning);
        Assert.False(File.Exists(Path.Combine(liveDir, "active-session.json")));
    }

    [Fact]
    public void LocalRulesEngine_ValidatesStructuredTextAndLogicalRules()
    {
        var structured = LocalRulesEngine.ValidateAndNormalize(new LocalRuleRecord
        {
            Name = "Apps",
            Mode = "structured",
            MatchType = "process_name",
            Target = "direct",
            Values = ["steam.exe, discord.exe"]
        });
        var lines = LocalRulesEngine.BuildRuleLines([structured]);
        Assert.Equal(["PROCESS-NAME,steam.exe,DIRECT", "PROCESS-NAME,discord.exe,DIRECT"], lines);

        var textRule = LocalRulesEngine.ValidateAndNormalize(new LocalRuleRecord
        {
            Name = "Raw",
            Mode = "text",
            Rules =
            [
                "DOMAIN-SUFFIX,openai.com,PROXY",
                "IP-CIDR,1.1.1.1/32,DIRECT,no-resolve",
                "AND,((NETWORK,UDP),(DST-PORT,443)),REJECT"
            ]
        });
        var textLines = LocalRulesEngine.BuildRuleLines([textRule]);
        Assert.Equal(
        [
            "DOMAIN-SUFFIX,openai.com,🚀 Proxy",
            "IP-CIDR,1.1.1.1/32,DIRECT,no-resolve",
            "AND,((NETWORK,UDP),(DST-PORT,443)),REJECT"
        ], textLines);
    }

    [Fact]
    public async Task AuditFixes_ProxySchemasDnsIpv6AlignmentAndShareLinkUnescaping()
    {
        // 1. ShareLinkParser preserves '+' in Reality pbk & passwords and parses VLESS insecure
        var vlessPlus = "vless://11111111-2222-3333-4444-555555555555@jp.example.com:443?security=reality&sni=example.com&pbk=abc+def+123&allowInsecure=1#JP+Node";
        var parsedVless = ShareLinkParser.ParseSingleLink(vlessPlus);
        Assert.NotNull(parsedVless);
        Assert.Equal("abc+def+123", parsedVless!.Reality?.PublicKey);
        Assert.True(parsedVless.SkipCertVerify);

        // 2. CoreConfigBuilder emits valid Mihomo schemas for http+tls, hysteria v1, tuic, anytls, aligns ipv6/dns.ipv6, and filters GeoData extra rules
        var profile = new HydratedSubscription
        {
            Id = "audit-sub",
            Name = "Audit Profile",
            Nodes =
            [
                new ProxyNode { Name = "HTTPS Proxy", Type = "http", Server = "proxy.example.com", Port = 443, Tls = true, Username = "u", Password = "p+1" },
                new ProxyNode { Name = "Hy1 Node", Type = "hysteria", Server = "hy1.example.com", Port = 443, AuthStr = "plain-auth", Up = "50", Down = "200" },
                new ProxyNode { Name = "TUIC Node", Type = "tuic", Server = "tuic.example.com", Port = 443, Uuid = "11111111-2222-3333-4444-555555555555", Password = "pw", CongestionControl = "cubic" },
                new ProxyNode { Name = "AnyTLS Node", Type = "anytls", Server = "any.example.com", Port = 443, Password = "pw", IdleCheck = "30s", IdleTimeout = "60" }
            ]
        };

        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                CoreType = AppConstants.CoreTypeMihomo,
                EnableIpv6 = false,
                EnableDnsOverride = true,
                DnsStrategy = "ipv6_only",
                EnableTun = false
            },
            HasGeoData = false,
            ExtraRules = ["GEOIP,CN,DIRECT", "SRC-GEOIP,CN,DIRECT", "DOMAIN-SUFFIX,example.org,DIRECT"]
        });

        Assert.DoesNotContain("type: https", built.Yaml);
        Assert.Contains("auth-str: plain-auth", built.Yaml);
        Assert.Contains("congestion-controller: cubic", built.Yaml);
        Assert.Contains("idle-session-check-interval: 30", built.Yaml);
        Assert.Contains("idle-session-timeout: 60", built.Yaml);
        Assert.DoesNotContain("idle-session-check-interval: '30'", built.Yaml);
        Assert.DoesNotContain("ipv6: true", built.Yaml);
        Assert.Contains("use-hosts: true", built.Yaml);
        Assert.Contains("use-system-hosts: true", built.Yaml);
        Assert.DoesNotContain("GEOIP,CN", built.Yaml);
        Assert.DoesNotContain("SRC-GEOIP,CN", built.Yaml);
        Assert.Contains("DOMAIN-SUFFIX,example.org,DIRECT", built.Yaml);

        // Validate generated config against real mihomo.exe -t
        var store = new AppStore(_tempDir);
        store.UpdateSettings(s => s.CoreType = AppConstants.CoreTypeMihomo);
        using var core = new CoreManager(store);
        var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
        Assert.True(ok, $"mihomo -t failed for audit schema config:\n{output}");
    }

    [Fact]
    public async Task DeepAudit_YamlScalarCoercionPassthroughNormalizationAndHttpOpts()
    {
        var yaml = """
            proxies:
              - name: RealityNumericShortId
                type: vless
                server: reality.example.com
                port: 443
                uuid: 11111111-2222-3333-4444-555555555555
                tls: true
                reality-opts:
                  public-key: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
                  short-id: 01234567
              - name: RealitySciShortId
                type: vless
                server: reality2.example.com
                port: 443
                uuid: 11111111-2222-3333-4444-555555555555
                tls: true
                reality-opts:
                  public-key: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
                  short-id: 0123e4
              - name: SsNumericPass
                type: shadowsocks
                server: ss.example.com
                port: 8388
                cipher: aes-128-gcm
                password: 001234
              - name: Hy2Alias
                type: hy2
                server: hy2.example.com
                port: 443
                password: secret
              - name: HttpsAlias
                type: https
                server: https.example.com
                port: 443
              - name: UnsupportedProto
                type: bogus_unknown_proto
                server: bad.example.com
                port: 443
              - name: LiteralSlash\\U0001F600
                type: ss
                server: esc.example.com
                port: 8388
                cipher: aes-128-gcm
                password: pw
            """;

        var parsed = ClashYamlParser.Parse(yaml);
        var reality1 = Assert.Single(parsed.Nodes, n => n.Name == "RealityNumericShortId");
        var reality2 = Assert.Single(parsed.Nodes, n => n.Name == "RealitySciShortId");
        var ssNode = Assert.Single(parsed.Nodes, n => n.Name == "SsNumericPass");

        Assert.Equal("01234567", reality1.Reality?.ShortId);
        Assert.Equal("0123e4", reality2.Reality?.ShortId);
        Assert.Equal("001234", ssNode.Password);

        // Add a non-passthrough HTTP transport node to verify http-opts emission
        var httpNode = new ProxyNode
        {
            Name = "VmessHttp",
            Type = "vmess",
            Server = "vm.example.com",
            Port = 80,
            Uuid = "11111111-2222-3333-4444-555555555555",
            Network = "http",
            H2Opts = new H2Options { Path = "/stream", Host = ["cdn.example.com"] }
        };

        var profile = new HydratedSubscription
        {
            Id = "deep-audit-sub",
            Name = "Deep Audit",
            Nodes = [.. parsed.Nodes, httpNode]
        };

        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { CoreType = AppConstants.CoreTypeMihomo, MixedPort = 27890, ClashApiPort = 29090, EnableTun = false },
            HasGeoData = false
        });

        Assert.DoesNotContain("type: shadowsocks", built.Yaml);
        Assert.DoesNotContain("type: hy2", built.Yaml);
        Assert.DoesNotContain("type: https", built.Yaml);
        Assert.DoesNotContain("bogus_unknown_proto", built.Yaml);
        Assert.Contains("type: hysteria2", built.Yaml);
        Assert.Contains("short-id: '01234567'", built.Yaml);
        Assert.Contains("short-id: '0123e4'", built.Yaml);
        Assert.Contains("http-opts:", built.Yaml);
        Assert.Contains("\\U0001F600", built.Yaml);
        Assert.DoesNotContain("\U0001F600", built.Yaml);

        var store = new AppStore(_tempDir);
        store.UpdateSettings(s => s.CoreType = AppConstants.CoreTypeMihomo);
        using var core = new CoreManager(store);
        var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
        Assert.True(ok, $"mihomo -t failed for deep-audit config:\n{output}");
    }

    [Fact]
    public void DeepAudit_ShareLinksReservedNamesLocalRulesAndRedaction()
    {
        // 1. SIP002 percent-encoded base64 padding (%3D) and trailing-slash legacy ss://
        var userInfoB64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("aes-128-gcm:pass1")); // ends with '='
        var sip002 = $"ss://{Uri.EscapeDataString(userInfoB64)}@1.2.3.4:8388#SIP002";
        var legacyB64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("aes-256-gcm:pass2@5.6.7.8:8388"));
        var legacySlash = $"ss://{legacyB64}/#LegacySlash";
        var vmessJson = """{"v":"2","ps":"VmessHash","add":"vm.example.com","port":"443","id":"11111111-2222-3333-4444-555555555555","aid":"0","net":"ws","tls":"tls"}""";
        var vmessWithHash = $"vmess://{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(vmessJson))}#ExternalRemark";

        var parsed = SubscriptionService.ParseContent($"{sip002}\n{legacySlash}\n{vmessWithHash}").Nodes;
        Assert.Equal(3, parsed.Count);
        Assert.Equal("pass1", parsed[0].Password);
        Assert.Equal("5.6.7.8", parsed[1].Server);
        Assert.Equal("vm.example.com", parsed[2].Server);

        // 2. Case-insensitive reserved names deduplication
        var nodes = new List<ProxyNode>
        {
            new() { Name = "Direct", Type = "ss", Server = "1.1.1.1", Port = 443 },
            new() { Name = "Global", Type = "ss", Server = "1.1.1.2", Port = 443 },
            new() { Name = "Reject", Type = "ss", Server = "1.1.1.3", Port = 443 }
        };
        SubscriptionService.DeduplicateNodeNames(nodes);
        Assert.All(nodes, n => Assert.DoesNotContain(n.Name.ToUpperInvariant(), new[] { "DIRECT", "GLOBAL", "REJECT" }));

        // 3. LocalRulesEngine wildcards, IPv6 CIDR, invalid CIDR rejection, YAML header filtering
        var validRule = LocalRulesEngine.ValidateAndNormalize(new LocalRuleRecord
        {
            Name = "Wildcard",
            Mode = "structured",
            MatchType = "domain",
            Target = "proxy",
            Values = ["*.example.com", "exact.test"]
        });
        var cidrRule = LocalRulesEngine.ValidateAndNormalize(new LocalRuleRecord
        {
            Name = "Cidrs",
            Mode = "structured",
            MatchType = "ip_cidr",
            Target = "direct",
            Values = ["2001:db8::/32", "10.0.0.0/8"]
        });
        Assert.Throws<ArgumentException>(() => LocalRulesEngine.ValidateAndNormalize(new LocalRuleRecord
        {
            Name = "BadCidr",
            Mode = "structured",
            MatchType = "ip_cidr",
            Target = "direct",
            Values = ["not-an-ip/24"]
        }));

        var clashRules = LocalRulesEngine.BuildRuleLines([validRule, cidrRule]);
        Assert.Contains($"DOMAIN-WILDCARD,*.example.com,{AppConstants.ProxyGroup}", clashRules);
        Assert.Contains($"DOMAIN,exact.test,{AppConstants.ProxyGroup}", clashRules);
        Assert.Contains("IP-CIDR6,2001:db8::/32,DIRECT", clashRules);
        Assert.Contains("IP-CIDR,10.0.0.0/8,DIRECT", clashRules);

        var yamlRuleSet = "behavior: classical\nrules:\n  - IP-CIDR,1.2.3.0/24,no-resolve\n  - DOMAIN-SUFFIX,github.com\n";
        var convertedSet = LocalRulesEngine.RuleListToClashRules(yamlRuleSet, "proxy");
        Assert.Contains($"IP-CIDR,1.2.3.0/24,{AppConstants.ProxyGroup},no-resolve", convertedSet);
        Assert.Contains($"DOMAIN-SUFFIX,github.com,{AppConstants.ProxyGroup}", convertedSet);
        Assert.DoesNotContain(convertedSet, r => r.Contains("behavior:") || r.Contains("rules:"));

        // 4. Toolbox redaction covers anytls / hy2 / hysteria
        var redacted = ToolboxService.RedactText("anytls://secret@host:443 hy2://pw@host:443 hysteria://tok@host:443", []);
        Assert.DoesNotContain("secret", redacted);
        Assert.DoesNotContain("pw@host", redacted);
        Assert.DoesNotContain("tok@host", redacted);
    }

    [Fact]
    public async Task DartTunConfig_UsesDartTunDeviceNameFakeIpAndValidatesWithRealMihomo()
    {
        Assert.Equal("Dart TUN", AppConstants.TunDeviceName);
        Assert.Equal("Dart TUN", AppConstants.TunDisplayName);

        var profile = new HydratedSubscription
        {
            Id = "tun-test",
            Name = "TUN Test",
            Nodes = [new ProxyNode { Name = "HK 01", Type = "ss", Server = "1.2.3.4", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }]
        };

        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                CoreType = AppConstants.CoreTypeMihomo,
                MixedPort = 27892,
                ClashApiPort = 29092,
                EnableTun = true,
                EnableDnsOverride = false
            },
            HasGeoData = false
        });

        Assert.Contains("device: Dart TUN", built.Yaml);
        Assert.Contains("inet4-address:", built.Yaml);
        Assert.Contains("enhanced-mode: fake-ip", built.Yaml);
        Assert.Contains("mtu: 1500", built.Yaml);
        Assert.Contains("find-process-mode: 'off'", built.Yaml);
        Assert.Contains("store-fake-ip: true", built.Yaml);
        Assert.Contains("sniffer:", built.Yaml);
        Assert.Contains("parse-pure-ip: true", built.Yaml);

        var store = new AppStore(_tempDir);
        store.UpdateSettings(s => s.CoreType = AppConstants.CoreTypeMihomo);
        using var core = new CoreManager(store);
        var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
        Assert.True(ok, $"mihomo -t failed for Dart TUN config:\n{output}");
    }

    [Fact]
    public async Task WebRoutingFix_MapsMainProxiesGroupSkipsInfoNodesAndOptimizesDnsSnifferTun()
    {
        const string sourceYaml = """
            proxies:
              - name: 当前流量：20.70G / 500.00G
                type: ss
                server: 127.0.0.1
                port: 1
                cipher: aes-256-gcm
                password: dummy
              - name: 套餐到期：2026-12-31
                type: ss
                server: 127.0.0.1
                port: 2
                cipher: aes-256-gcm
                password: dummy
              - name: 🇺🇸 USA 12
                type: ss
                server: us.example.com
                port: 8388
                cipher: aes-256-gcm
                password: pass
              - name: 🇭🇰 HK 01
                type: ss
                server: hk.example.com
                port: 8388
                cipher: aes-256-gcm
                password: pass
            proxy-groups:
              - name: Proxies
                type: select
                proxies:
                  - 当前流量：20.70G / 500.00G
                  - 套餐到期：2026-12-31
                  - 🇺🇸 USA 12
                  - 🇭🇰 HK 01
              - name: Streaming
                type: select
                proxies:
                  - 当前流量：20.70G / 500.00G
                  - 🇺🇸 USA 12
                  - 🇭🇰 HK 01
            rules:
              - DOMAIN-SUFFIX,cdnjs.cloudflare.com,Proxies
              - DOMAIN-SUFFIX,netflix.com,Streaming
              - GEOIP,CN,DIRECT
              - MATCH,Proxies
            """;

        var parsed = SubscriptionService.ParseContent(sourceYaml);
        var profile = new HydratedSubscription
        {
            Id = "sub-routing-fix",
            Name = "Routing Fix",
            Nodes = parsed.Nodes,
            PolicyGroups = parsed.PolicyGroups,
            ClashRules = parsed.ClashRules
        };

        // 1. Proxies main selector infers "proxy" -> follows 🚀 Proxy instead of staying on dead info node
        var prepared = PolicyGroupNormalizer.PrepareSourcePolicyGroups(profile.PolicyGroups, profile.Nodes.Select(n => n.Name).ToList(), []);
        Assert.Equal("proxy", PolicyGroupNormalizer.InferRuleGroupMode(prepared.Single(g => g.Name == "Proxies")));
        Assert.Equal("source", PolicyGroupNormalizer.InferRuleGroupMode(prepared.Single(g => g.Name == "Streaming")));
        Assert.True(PolicyGroupNormalizer.IsInfoPseudoNodeName("当前流量：20.70G / 500.00G"));
        Assert.True(PolicyGroupNormalizer.IsInfoPseudoNodeName("套餐到期：2026-12-31"));
        Assert.False(PolicyGroupNormalizer.IsInfoPseudoNodeName("🇺🇸 USA 12"));

        // 2. Streaming ("source") never defaults onto an info pseudo-node
        var applied = PolicyGroupNormalizer.ApplySourceGroupSelections(prepared, profile.Nodes.Select(n => n.Name).ToList(), null);
        Assert.Equal(AppConstants.AutoGroup, applied.Single(g => g.Name == "Streaming").Default);

        // 3. Built config routes Proxies rules to 🚀 Proxy, deduplicates GEOIP,CN,DIRECT, excludes info nodes from Auto/Smart/Fallback,
        //    sets TUN MTU 1500, sniffer, fast domestic DNS + remote fallback + geosite:cn fake-ip-filter, and validates with real mihomo -t!
        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                CoreType = AppConstants.CoreTypeMihomo,
                MixedPort = 27894,
                ClashApiPort = 29094,
                EnableTun = true,
                EnableDnsOverride = false,
                EnableIpv6 = false
            },
            Selected = "🇺🇸 USA 12",
            HasGeoData = true
        });

        Assert.Contains($"DOMAIN-SUFFIX,cdnjs.cloudflare.com,{AppConstants.ProxyGroup}", built.Yaml);
        Assert.Contains($"MATCH,{AppConstants.ProxyGroup}", built.Yaml);
        Assert.Equal(1, built.Yaml.Split('\n').Count(l => l.Trim() is "- GEOIP,CN,DIRECT" or "- 'GEOIP,CN,DIRECT'"));
        Assert.Contains("mtu: 1500", built.Yaml);
        Assert.Contains("find-process-mode: 'off'", built.Yaml);
        Assert.Contains("store-fake-ip: true", built.Yaml);
        Assert.Contains("'geosite:cn'", built.Yaml);
        Assert.Contains("'geosite:cn,private':", built.Yaml);
        Assert.Contains("'geosite:gfw,geolocation-!cn':", built.Yaml);
        Assert.Contains("fallback:", built.Yaml);
        Assert.Contains("geoip-code: CN", built.Yaml);
        Assert.Contains("sniffer:", built.Yaml);
        Assert.DoesNotContain("'1.1.1.1'", built.Yaml);

        // Verify Auto / Smart / Fallback proxy-groups exclude dummy traffic-info pseudo-nodes
        var yamlStream = new YamlDotNet.RepresentationModel.YamlStream();
        yamlStream.Load(new StringReader(built.Yaml));
        var rootMap = (YamlDotNet.RepresentationModel.YamlMappingNode)yamlStream.Documents[0].RootNode;
        var groupsSeq = (YamlDotNet.RepresentationModel.YamlSequenceNode)rootMap.Children[new YamlDotNet.RepresentationModel.YamlScalarNode("proxy-groups")];
        foreach (var grpName in new[] { AppConstants.AutoGroup, AppConstants.SmartGroup, AppConstants.FallbackGroup })
        {
            var grpMap = groupsSeq.Children
                .OfType<YamlDotNet.RepresentationModel.YamlMappingNode>()
                .Single(m => ((YamlDotNet.RepresentationModel.YamlScalarNode)m.Children[new YamlDotNet.RepresentationModel.YamlScalarNode("name")]).Value == grpName);
            var members = ((YamlDotNet.RepresentationModel.YamlSequenceNode)grpMap.Children[new YamlDotNet.RepresentationModel.YamlScalarNode("proxies")])
                .Children
                .OfType<YamlDotNet.RepresentationModel.YamlScalarNode>()
                .Select(s => s.Value)
                .ToList();
            Assert.DoesNotContain("当前流量：20.70G / 500.00G", members);
            Assert.DoesNotContain("套餐到期：2026-12-31", members);
            Assert.Contains("🇺🇸 USA 12", members);
        }

        var store = new AppStore(_tempDir);
        store.UpdateSettings(s => s.CoreType = AppConstants.CoreTypeMihomo);
        using var core = new CoreManager(store);
        var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
        Assert.True(ok, $"mihomo -t failed for WebRoutingFix config:\n{output}");
        Assert.DoesNotContain("level=warning", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProfileDnsAndHostsPassthrough_MergesSafelyInTunAndSystemProxyAndRespectsToggle()
    {
        const string vendorYaml = """
            hosts:
              alias-node.vendor.example: real-node.vendor.example
              '*.corp.internal':
                - 10.0.0.10
                - 10.0.0.11
            dns:
              enable: true
              ipv6: true
              listen: 127.0.0.1:7874
              use-hosts: true
              enhanced-mode: fake-ip
              fake-ip-range: 198.18.0.1/15
              proxy-server-nameserver:
                - udp://127.0.0.1:7874
              default-nameserver:
                - 119.29.29.29
                - 223.5.5.5
              direct-nameserver:
                - 119.29.29.29
                - 223.5.5.5
              nameserver:
                - https://private-doh.vendor.example:44443/dns-query/test-uuid-1234
              nameserver-policy:
                '+.corp.internal': 10.0.0.53
              fake-ip-filter:
                - alias-node.vendor.example
                - private-doh.vendor.example
                - '+.corp.internal'
            proxies:
              - name: 🇭🇰 HK 01
                type: ss
                server: alias-node.vendor.example
                port: 8388
                cipher: aes-256-gcm
                password: pass
            rules:
              - GEOIP,CN,DIRECT
              - MATCH,🚀 Proxy
            """;

        var parsed = SubscriptionService.ParseContent(vendorYaml);
        Assert.Equal("clash", parsed.Format);
        Assert.Equal(2, parsed.ClashHosts.Count);
        Assert.Equal(["real-node.vendor.example"], parsed.ClashHosts["alias-node.vendor.example"]);
        Assert.NotNull(parsed.ClashDns);
        Assert.Contains("https://private-doh.vendor.example:44443/dns-query/test-uuid-1234", parsed.ClashDns!.Nameserver);

        var profile = new HydratedSubscription
        {
            Id = "vendor-dns-sub",
            Name = "Vendor Private DNS",
            Format = "clash",
            Nodes = parsed.Nodes,
            PolicyGroups = parsed.PolicyGroups,
            ClashRules = parsed.ClashRules,
            ClashHosts = parsed.ClashHosts,
            ClashDns = parsed.ClashDns,
            Raw = vendorYaml
        };

        var store = new AppStore(_tempDir);
        store.UpdateSettings(s => s.CoreType = AppConstants.CoreTypeMihomo);
        using var core = new CoreManager(store);

        // 1. TUN mode with UseProfileDns = true: preserves hosts, private DoH, nameserver-policy, fake-ip-filter,
        //    strips self-loopback udp://127.0.0.1:7874, enforces Dart's ipv6 & safe fake-ip-range, and passes real mihomo -t!
        var builtTun = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                CoreType = AppConstants.CoreTypeMihomo,
                MixedPort = 27895,
                ClashApiPort = 29095,
                EnableTun = true,
                EnableIpv6 = false,
                UseProfileDns = true,
                EnableDnsOverride = false
            },
            HasGeoData = true
        });
        Assert.Contains("hosts:", builtTun.Yaml);
        Assert.Contains("alias-node.vendor.example: real-node.vendor.example", builtTun.Yaml);
        Assert.Contains("proxy-server-nameserver-policy:", builtTun.Yaml);
        Assert.Contains("alias-node.vendor.example,real-node.vendor.example", builtTun.Yaml);
        Assert.Contains("https://private-doh.vendor.example:44443/dns-query/test-uuid-1234#DIRECT", builtTun.Yaml);
        Assert.Contains("private-doh.vendor.example:", builtTun.Yaml);
        Assert.Contains("'+.corp.internal':", builtTun.Yaml);
        Assert.Contains("'10.0.0.53'", builtTun.Yaml);
        Assert.Contains("'geosite:cn'", builtTun.Yaml);
        Assert.Contains("'geosite:gfw,geolocation-!cn':", builtTun.Yaml);
        Assert.DoesNotContain("127.0.0.1:7874", builtTun.Yaml);
        Assert.DoesNotContain("198.18.0.1/15", builtTun.Yaml);
        Assert.Contains("enhanced-mode: fake-ip", builtTun.Yaml);
        Assert.Contains("ipv6: false", builtTun.Yaml);
        // Verify global dns.nameserver stays on domestic direct DNS and is NOT hijacked by private-doh
        var normalizedTunYaml = builtTun.Yaml.Replace("\r\n", "\n");
        var nsSectionStart = normalizedTunYaml.IndexOf("\n  nameserver:\n", StringComparison.Ordinal);
        var fbSectionStart = normalizedTunYaml.IndexOf("\n  fallback:\n", StringComparison.Ordinal);
        Assert.True(nsSectionStart > 0 && fbSectionStart > nsSectionStart);
        var globalNsSlice = normalizedTunYaml[nsSectionStart..fbSectionStart];
        Assert.Contains("223.5.5.5#DIRECT", globalNsSlice);
        Assert.DoesNotContain("private-doh.vendor.example", globalNsSlice);
        var (okTun, outTun) = await core.ValidateConfigYamlAsync(builtTun.Yaml);
        Assert.True(okTun, $"mihomo -t failed for TUN profile DNS:\n{outTun}");
        Assert.DoesNotContain("level=warning", outTun, StringComparison.OrdinalIgnoreCase);

        // Also validate the same scoped DNS YAML with real fletch.exe --check
        store.UpdateSettings(s => s.CoreType = AppConstants.CoreTypeFletch);
        core.InvalidateBinaryCache();
        if (core.ResolveBinaryPath() != null)
        {
            var (okFletchTun, outFletchTun) = await core.ValidateConfigYamlAsync(builtTun.Yaml);
            Assert.True(okFletchTun, $"fletch --check failed for TUN profile DNS:\n{outFletchTun}");
        }
        store.UpdateSettings(s => s.CoreType = AppConstants.CoreTypeMihomo);
        core.InvalidateBinaryCache();

        // 2. System Proxy mode with UseProfileDns = true: still preserves hosts & private DNS, uses redir-host!
        var builtSysProxy = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                CoreType = AppConstants.CoreTypeMihomo,
                MixedPort = 27896,
                ClashApiPort = 29096,
                EnableTun = false,
                EnableIpv6 = false,
                UseProfileDns = true,
                EnableDnsOverride = false
            },
            HasGeoData = true
        });
        Assert.Contains("hosts:", builtSysProxy.Yaml);
        Assert.Contains("https://private-doh.vendor.example:44443/dns-query/test-uuid-1234", builtSysProxy.Yaml);
        Assert.Contains("enhanced-mode: redir-host", builtSysProxy.Yaml);
        var (okSys, outSys) = await core.ValidateConfigYamlAsync(builtSysProxy.Yaml);
        Assert.True(okSys, $"mihomo -t failed for SystemProxy profile DNS:\n{outSys}");

        // 3. UseProfileDns = false: ignores profile hosts & private DNS completely and falls back to Dart's built-in DNS
        var builtDisabled = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                CoreType = AppConstants.CoreTypeMihomo,
                MixedPort = 27897,
                ClashApiPort = 29097,
                EnableTun = true,
                UseProfileDns = false,
                EnableDnsOverride = false
            },
            HasGeoData = true
        });
        Assert.DoesNotContain("\nhosts:", builtDisabled.Yaml);
        Assert.DoesNotContain("real-node.vendor.example", builtDisabled.Yaml);
        Assert.DoesNotContain("private-doh.vendor.example", builtDisabled.Yaml);
        Assert.Contains("'geosite:gfw,geolocation-!cn':", builtDisabled.Yaml);

        // 4. EnableDnsOverride = true + UseProfileDns = true: overrides upstream servers with custom DNS, keeps hosts & fake-ip-filter!
        var builtOverride = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                CoreType = AppConstants.CoreTypeMihomo,
                MixedPort = 27898,
                ClashApiPort = 29098,
                EnableTun = true,
                UseProfileDns = true,
                EnableDnsOverride = true,
                DnsRemote = "https://9.9.9.9/dns-query"
            },
            HasGeoData = true
        });
        Assert.Contains("hosts:", builtOverride.Yaml);
        Assert.Contains("alias-node.vendor.example: real-node.vendor.example", builtOverride.Yaml);
        Assert.Contains("https://9.9.9.9/dns-query", builtOverride.Yaml);
        Assert.DoesNotContain("private-doh.vendor.example:44443", builtOverride.Yaml);
        Assert.Contains("private-doh.vendor.example", builtOverride.Yaml); // preserved in fake-ip-filter
        var (okOv, outOv) = await core.ValidateConfigYamlAsync(builtOverride.Yaml);
        Assert.True(okOv, $"mihomo -t failed for Override + ProfileHosts:\n{outOv}");

        // 5. Targeted policy-only profile (no custom nameserver) overlays onto Dart's optimized split DNS
        const string targetedYaml = """
            hosts:
              intranet.corp.local: 10.20.30.40
            dns:
              enable: true
              nameserver-policy:
                '+.corp.local': 10.20.30.53
              fake-ip-filter:
                - '+.corp.local'
            proxies:
              - name: 🇭🇰 HK 01
                type: ss
                server: hk.example.com
                port: 8388
                cipher: aes-256-gcm
                password: pass
            rules:
              - MATCH,🚀 Proxy
            """;
        var targetedParsed = SubscriptionService.ParseContent(targetedYaml);
        var builtTargeted = CoreConfigBuilder.Build(new HydratedSubscription
        {
            Id = "targeted-sub",
            Name = "Targeted",
            Nodes = targetedParsed.Nodes,
            ClashHosts = targetedParsed.ClashHosts,
            ClashDns = targetedParsed.ClashDns
        }, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { CoreType = AppConstants.CoreTypeMihomo, EnableTun = true, UseProfileDns = true, EnableDnsOverride = false },
            HasGeoData = true
        });
        Assert.Contains("intranet.corp.local: '10.20.30.40'", builtTargeted.Yaml);
        Assert.Contains("'+.corp.local':", builtTargeted.Yaml);
        Assert.Contains("'10.20.30.53'", builtTargeted.Yaml);
        Assert.Contains("'geosite:gfw,geolocation-!cn':", builtTargeted.Yaml);
        var (okTgt, outTgt) = await core.ValidateConfigYamlAsync(builtTargeted.Yaml);
        Assert.True(okTgt, $"mihomo -t failed for targeted profile DNS:\n{outTgt}");

        // 6. Lazy hydration from pre-existing saved .raw file (simulates profile saved before this feature existed)
        var legacySub = new HydratedSubscription
        {
            Id = "legacy-saved-sub",
            Name = "Legacy Saved",
            Format = "clash",
            Nodes = parsed.Nodes,
            ClashHosts = [],
            ClashDns = null,
            Raw = vendorYaml
        };
        store.SaveSubscription(legacySub, makeActiveIfNone: true);
        store.TrimMemoryCache();
        var reloaded = store.GetSubscription("legacy-saved-sub");
        Assert.NotNull(reloaded);
        Assert.NotNull(reloaded!.ClashDns);
        Assert.Contains("https://private-doh.vendor.example:44443/dns-query/test-uuid-1234", reloaded.ClashDns!.Nameserver);
        Assert.True(reloaded.ClashHosts.ContainsKey("alias-node.vendor.example"));
    }

    [Fact]
    public async Task BackgroundDeepSleep_PausesIdleSweepsAndUsesLightweightNodeSnapshotWithoutReloadingStore()
    {
        // 1. Sweep gating logic: foreground runs both; deep sleep only runs the actively selected dynamic group
        Assert.True(DartController.ShouldRunBackgroundSweep(isDeepSleep: false, selectedNode: "🇺🇸 USA 12", targetGroup: AppConstants.AutoGroup));
        Assert.True(DartController.ShouldRunBackgroundSweep(isDeepSleep: false, selectedNode: "🇺🇸 USA 12", targetGroup: AppConstants.SmartGroup));
        Assert.False(DartController.ShouldRunBackgroundSweep(isDeepSleep: true, selectedNode: "🇺🇸 USA 12", targetGroup: AppConstants.AutoGroup));
        Assert.False(DartController.ShouldRunBackgroundSweep(isDeepSleep: true, selectedNode: "🇺🇸 USA 12", targetGroup: AppConstants.SmartGroup));
        Assert.True(DartController.ShouldRunBackgroundSweep(isDeepSleep: true, selectedNode: AppConstants.AutoGroup, targetGroup: AppConstants.AutoGroup));
        Assert.False(DartController.ShouldRunBackgroundSweep(isDeepSleep: true, selectedNode: AppConstants.AutoGroup, targetGroup: AppConstants.SmartGroup));
        Assert.False(DartController.ShouldRunBackgroundSweep(isDeepSleep: true, selectedNode: AppConstants.SmartGroup, targetGroup: AppConstants.AutoGroup));
        Assert.True(DartController.ShouldRunBackgroundSweep(isDeepSleep: true, selectedNode: AppConstants.SmartGroup, targetGroup: AppConstants.SmartGroup));

        // 2. Live DartController start + TrimMemoryCache: GetRoutableSweepNodesAsync reads lightweight snapshot
        //    WITHOUT deserializing the full subscription back into AppStore's memory cache!
        var liveDir = Path.Combine(_tempDir, "deepsleep-sweep");
        using var ctrl = new DartController(liveDir);
        var mixedPort = GetFreeLoopbackPort();
        var apiPort = GetFreeLoopbackPort();
        var deepSleepCoreType = ctrl.Core.ResolveBinaryPathForCore(AppConstants.CoreTypeFletch) != null
            ? AppConstants.CoreTypeFletch
            : AppConstants.CoreTypeMihomo;
        ctrl.Store.UpdateSettings(s =>
        {
            s.CoreType = deepSleepCoreType;
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiPort;
            s.AutoSetSystemProxy = false;
            s.EnableTun = false;
        });

        var sub = new HydratedSubscription
        {
            Id = "ds-sub",
            Name = "Deep Sleep Test",
            Format = "clash",
            Nodes =
            [
                new ProxyNode { Name = "当前流量：20G / 500G", Type = "ss", Server = "127.0.0.1", Port = 1, Cipher = "aes-256-gcm", Password = "x" },
                new ProxyNode { Name = "🇺🇸 USA 12", Type = "ss", Server = "us.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" },
                new ProxyNode { Name = "🇭🇰 HK 01", Type = "ss", Server = "hk.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }
            ],
            ClashRules = ["DOMAIN-SUFFIX,example.com,DIRECT", "MATCH,🚀 Proxy"]
        };
        ctrl.Store.SaveSubscription(sub, makeActiveIfNone: true);
        ctrl.Store.SelectedNode = "🇺🇸 USA 12";

        await ctrl.StartCoreAsync();
        try
        {
            ctrl.SetBackgroundDeepSleep(true);
            Assert.True(ctrl.IsBackgroundDeepSleep);

            ctrl.Store.TrimMemoryCache();
            Assert.False(ctrl.Store.HasCachedProfile);

            var sweepNodes = await ctrl.GetRoutableSweepNodesAsync();
            Assert.Equal(2, sweepNodes.Count);
            Assert.DoesNotContain(sweepNodes, n => n.Name.Contains("当前流量"));
            Assert.All(sweepNodes, n => Assert.Null(n.RawProxy));
            Assert.False(ctrl.Store.HasCachedProfile);

            ctrl.SetBackgroundDeepSleep(false);
            Assert.False(ctrl.IsBackgroundDeepSleep);
        }
        finally
        {
            await ctrl.ShutdownAsync();
        }
    }

    [Fact]
    public async Task BackgroundDeepSleep_TrafficPausePowerGatingBatchCapsAndDueAutoUpdatesWorkCorrectly()
    {
        var dir = Path.Combine(_tempDir, "deepsleep-convergence");
        using var ctrl = new DartController(dir);

        // 1. Traffic stream gating: foreground active, deep sleep paused, tray hover pulse temporarily wakes,
        //    display-off always pauses even in foreground or during a tray hover pulse.
        var nowTick = Environment.TickCount64;
        Assert.True(ctrl.ShouldStreamTrafficNow(nowTick));

        ctrl.SetBackgroundDeepSleep(true);
        Assert.False(ctrl.ShouldStreamTrafficNow(Environment.TickCount64));

        ctrl.PulseTrafficStreamForTrayHover(5_000);
        Assert.True(ctrl.ShouldStreamTrafficNow(Environment.TickCount64));
        Assert.False(ctrl.ShouldStreamTrafficNow(Environment.TickCount64 + 10_000));

        ctrl.SetPowerSavingState(displayOff: true, lowPower: false);
        Assert.True(ctrl.IsDisplayOff);
        Assert.False(ctrl.ShouldStreamTrafficNow(Environment.TickCount64));

        ctrl.SetBackgroundDeepSleep(false);
        Assert.False(ctrl.ShouldStreamTrafficNow(Environment.TickCount64));

        ctrl.SetPowerSavingState(displayOff: false, lowPower: true);
        Assert.False(ctrl.IsDisplayOff);
        Assert.True(ctrl.IsLowPowerState);
        Assert.True(ctrl.ShouldStreamTrafficNow(Environment.TickCount64));

        // 2. Smart & Auto background batch caps across 108 nodes always include the active node
        var manyNodes = Enumerable.Range(1, 108)
            .Select(i => new ProxyNode { Name = $"Node-{i:D3}", Type = "anytls", Server = $"s{i}.example.com", Port = 443 })
            .ToList();
        var manyNames = manyNodes.Select(n => n.Name).ToList();
        var smart = new SmartSelectionEngine(Path.Combine(_tempDir, "smart-batch-cap"));
        var cursor = 0;

        var fullSmartBatch = smart.SelectProbeBatch(manyNodes, "Node-042", force: false, ref cursor);
        Assert.True(fullSmartBatch.Count >= 16);
        Assert.Contains("Node-042", fullSmartBatch);

        var deepSleepSmartBatch = smart.SelectProbeBatch(manyNodes, "Node-042", force: false, ref cursor, maxBatchOverride: 5);
        Assert.Equal(5, deepSleepSmartBatch.Count);
        Assert.Contains("Node-042", deepSleepSmartBatch);

        var displayOffSmartBatch = smart.SelectProbeBatch(manyNodes, "Node-042", force: false, ref cursor, maxBatchOverride: 3);
        Assert.Equal(3, displayOffSmartBatch.Count);
        Assert.Contains("Node-042", displayOffSmartBatch);

        var auto = new AutoNodeSelector();
        var deepSleepAutoBatch = auto.BuildProbeBatch(manyNames, currentNode: "Node-077", pinnedNode: null, forceAll: false, maxBatchOverride: 5);
        Assert.Equal(5, deepSleepAutoBatch.Count);
        Assert.Contains("Node-077", deepSleepAutoBatch);

        var displayOffAutoBatch = auto.BuildProbeBatch(manyNames, currentNode: "Node-077", pinnedNode: null, forceAll: false, maxBatchOverride: 3);
        Assert.Equal(3, displayOffAutoBatch.Count);
        Assert.Contains("Node-077", displayOffAutoBatch);

        // 3. Zero-clone due auto-update checks do not hydrate AppStore's profile cache
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sub = new HydratedSubscription
        {
            Id = "auto-sub",
            Name = "Auto Sub",
            Url = "https://sub.example.com/list",
            Format = "clash",
            AutoUpdateMinutes = 60,
            UpdatedAt = nowMs - 10 * 60_000L,
            Nodes = [new ProxyNode { Name = "🇭🇰 HK 01", Type = "ss", Server = "hk.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }]
        };
        ctrl.Store.SaveSubscription(sub, makeActiveIfNone: true);
        ctrl.Store.TrimMemoryCache();
        Assert.False(ctrl.Store.HasCachedProfile);

        var notDue = ctrl.Store.GetDueAutoUpdateTargets(nowMs);
        Assert.Empty(notDue.Subscriptions);
        Assert.Empty(notDue.CustomRuleSets);
        Assert.False(ctrl.Store.HasCachedProfile);

        var due = ctrl.Store.GetDueAutoUpdateTargets(nowMs + 55 * 60_000L);
        Assert.Single(due.Subscriptions);
        Assert.Equal("auto-sub", due.Subscriptions[0].Id);
        Assert.False(ctrl.Store.HasCachedProfile);

        // 4. Starting core while already in deep sleep trims AppStore's hydrated profile cache
        var mixedPort = GetFreeLoopbackPort();
        var apiPort = GetFreeLoopbackPort();
        var coreType = ctrl.Core.ResolveBinaryPathForCore(AppConstants.CoreTypeFletch) != null
            ? AppConstants.CoreTypeFletch
            : AppConstants.CoreTypeMihomo;
        ctrl.Store.UpdateSettings(s =>
        {
            s.CoreType = coreType;
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiPort;
            s.AutoSetSystemProxy = false;
            s.EnableTun = false;
        });
        ctrl.SetBackgroundDeepSleep(true);
        await ctrl.StartCoreAsync();
        try
        {
            Assert.False(ctrl.Store.HasCachedProfile);
        }
        finally
        {
            await ctrl.ShutdownAsync();
        }
    }

    [Fact]
    public async Task CustomFallbackOrder_PersistsMatchesFingerprintFallsBackCleanlyAndRoundTripsBackup()
    {
        var hk = new ProxyNode { Name = "🇭🇰 HK 01", Type = "ss", Server = "hk.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" };
        var jp = new ProxyNode { Name = "🇯🇵 JP 01", Type = "ss", Server = "jp.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" };
        var sg = new ProxyNode { Name = "🇸🇬 SG 01", Type = "ss", Server = "sg.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" };
        var reality = new ProxyNode
        {
            Name = "🇺🇸 US Reality",
            Type = "vless",
            Server = "us.example.com",
            Port = 443,
            Uuid = "11111111-2222-3333-4444-555555555555",
            Tls = true,
            Reality = new RealityOptions { PublicKey = "pub123", ShortId = "01ab" }
        };

        static List<string> ExtractFallbackMembers(string yaml)
        {
            var stream = new YamlDotNet.RepresentationModel.YamlStream();
            stream.Load(new StringReader(yaml));
            var root = (YamlDotNet.RepresentationModel.YamlMappingNode)stream.Documents[0].RootNode;
            var groups = (YamlDotNet.RepresentationModel.YamlSequenceNode)root.Children[new YamlDotNet.RepresentationModel.YamlScalarNode("proxy-groups")];
            var fb = groups.Children
                .OfType<YamlDotNet.RepresentationModel.YamlMappingNode>()
                .Single(m => ((YamlDotNet.RepresentationModel.YamlScalarNode)m.Children[new YamlDotNet.RepresentationModel.YamlScalarNode("name")]).Value == AppConstants.FallbackGroup);
            var proxies = (YamlDotNet.RepresentationModel.YamlSequenceNode)fb.Children[new YamlDotNet.RepresentationModel.YamlScalarNode("proxies")];
            return proxies.Children.OfType<YamlDotNet.RepresentationModel.YamlScalarNode>().Select(s => s.Value ?? "").ToList();
        }

        // 1. Custom order [JP 01, HK 01] emits exact priority order and excludes unconfigured nodes
        var profile = new HydratedSubscription
        {
            Id = "fb-sub",
            Name = "Fallback Test",
            Format = "clash",
            Nodes = [hk, jp, sg, reality],
            FallbackNodes =
            [
                new FallbackNodeEntry { Name = jp.Name, Fingerprint = Fingerprints.NodeFingerprint(jp) },
                new FallbackNodeEntry { Name = hk.Name, Fingerprint = Fingerprints.NodeFingerprint(hk) }
            ]
        };

        var builtCustom = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { CoreType = AppConstants.CoreTypeFletch, BlockQuic = false },
            HasGeoData = false
        });
        Assert.Equal([jp.Name, hk.Name], ExtractFallbackMembers(builtCustom.Yaml));

        // 2. Fingerprint fallback survives airport node rename (JP 01 -> JP 01 IPLC 2x)
        var jpRenamed = jp.Clone();
        jpRenamed.Name = "🇯🇵 JP 01 IPLC 2x";
        var renamedProfile = profile.Clone(includeRaw: false);
        renamedProfile.Nodes = [hk, jpRenamed, sg];
        var builtRenamed = CoreConfigBuilder.Build(renamedProfile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { CoreType = AppConstants.CoreTypeFletch, BlockQuic = false },
            HasGeoData = false
        });
        Assert.Equal([jpRenamed.Name, hk.Name], ExtractFallbackMembers(builtRenamed.Yaml));

        // 3. When all custom nodes are unsupported on Fletch (e.g. only VLESS Reality), gracefully falls back to all supported nodes
        var onlyIncompatFallback = profile.Clone(includeRaw: false);
        onlyIncompatFallback.FallbackNodes = [new FallbackNodeEntry { Name = reality.Name, Fingerprint = Fingerprints.NodeFingerprint(reality) }];
        var builtFallbackDefault = CoreConfigBuilder.Build(onlyIncompatFallback, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { CoreType = AppConstants.CoreTypeFletch, BlockQuic = false },
            HasGeoData = false
        });
        Assert.Equal([hk.Name, jp.Name, sg.Name], ExtractFallbackMembers(builtFallbackDefault.Yaml));

        // 4. AppStore persistence, preservation across subscription refresh, DartController quick actions, and Backup round-trip
        var storeDir = Path.Combine(_tempDir, "fb-store");
        using var ctrl = new DartController(storeDir);
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "fb-live",
            Name = "Airport",
            Nodes = [hk, jp, sg]
        }, makeActiveIfNone: true);

        await ctrl.SetFallbackPrimaryNodeAsync(sg);
        await ctrl.AddFallbackBackupNodeAsync(hk);
        await ctrl.SetFallbackPrimaryNodeAsync(jp); // Promotes JP to #1 -> [JP, SG, HK]
        Assert.Equal([jp.Name, sg.Name, hk.Name], ctrl.Store.GetSubscriptionFallbackNodes("fb-live").Select(e => e.Name).ToList());

        // Refreshing subscription (FallbackNodes = null) preserves custom Fallback order
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "fb-live",
            Name = "Airport Refreshed",
            Nodes = [hk, jp, sg],
            FallbackNodes = null
        }, makeActiveIfNone: false);
        Assert.Equal([jp.Name, sg.Name, hk.Name], ctrl.Store.GetSubscriptionFallbackNodes("fb-live").Select(e => e.Name).ToList());

        // Remove SG -> [JP, HK]
        await ctrl.RemoveFallbackNodeAsync(sg);
        Assert.Equal([jp.Name, hk.Name], ctrl.Store.GetSubscriptionFallbackNodes("fb-live").Select(e => e.Name).ToList());

        // Backup export & restore preserves custom Fallback order
        var backupFile = Path.Combine(_tempDir, "fb-backup.json");
        ctrl.Backups.ExportBackup(backupFile);
        await ctrl.SetActiveProfileFallbackNodesAsync(null);
        Assert.Empty(ctrl.Store.GetSubscriptionFallbackNodes("fb-live"));

        var summary = ctrl.Backups.SelectBackupFile(backupFile);
        ctrl.Backups.RestoreSelectedBackup(summary.Token);
        var reloadedStore = new AppStore(storeDir);
        Assert.Equal([jp.Name, hk.Name], reloadedStore.GetSubscriptionFallbackNodes("fb-live").Select(e => e.Name).ToList());
    }

    [Fact]
    public void PolicyGroupSelection_PreservesOriginalMemberOrderAndIncludesLiveSwitchSentinels()
    {
        var nodes = new List<ProxyNode>
        {
            new() { Name = "🇭🇰 HK 01", Type = "ss", Server = "1.1.1.1", Port = 443, Cipher = "aes-128-gcm", Password = "p1" },
            new() { Name = "🇯🇵 JP 01", Type = "ss", Server = "1.1.1.2", Port = 443, Cipher = "aes-128-gcm", Password = "p2" },
            new() { Name = "🇸🇬 SG 01", Type = "ss", Server = "1.1.1.3", Port = 443, Cipher = "aes-128-gcm", Password = "p3" }
        };
        var sourceGroups = new List<PolicyGroup>
        {
            new()
            {
                Name = "Streaming",
                Type = "select",
                Members = ["🇭🇰 HK 01", "🇯🇵 JP 01", "🇸🇬 SG 01"]
            }
        };

        var proxyNames = nodes.Select(n => n.Name).ToList();
        var prepared = PolicyGroupNormalizer.PrepareSourcePolicyGroups(sourceGroups, proxyNames, []);
        var applied = PolicyGroupNormalizer.ApplySourceGroupSelections(
            prepared,
            proxyNames,
            new Dictionary<string, string> { ["Streaming"] = "🇸🇬 SG 01" });

        var streaming = Assert.Single(applied);
        // Selected node is persisted in Default without hoisting it to index 0.
        Assert.Equal("🇸🇬 SG 01", streaming.Default);
        Assert.Equal(
            [AppConstants.AutoGroup, AppConstants.SmartGroup, AppConstants.FallbackGroup, "🇭🇰 HK 01", "🇯🇵 JP 01", "🇸🇬 SG 01"],
            streaming.Members);

        // Built YAML preserves natural order and appends 🚀 Proxy / DIRECT / REJECT for zero-restart live switching.
        var profile = new HydratedSubscription
        {
            Id = "pg-order",
            Name = "Order Test",
            Format = "clash-yaml",
            Nodes = nodes,
            PolicyGroups = sourceGroups,
            ClashRules = ["DOMAIN-SUFFIX,netflix.com,Streaming", "MATCH,Streaming"]
        };
        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                CoreType = AppConstants.CoreTypeFletch,
                MixedPort = 27895,
                ClashApiPort = 29095,
                RuleGroupSelections = new Dictionary<string, string> { ["Streaming"] = "🇸🇬 SG 01" }
            },
            Selected = "🇭🇰 HK 01",
            HasGeoData = true
        });

        var yamlStream = new YamlDotNet.RepresentationModel.YamlStream();
        yamlStream.Load(new StringReader(built.Yaml));
        var rootMap = (YamlDotNet.RepresentationModel.YamlMappingNode)yamlStream.Documents[0].RootNode;
        var groupsSeq = (YamlDotNet.RepresentationModel.YamlSequenceNode)rootMap.Children[new YamlDotNet.RepresentationModel.YamlScalarNode("proxy-groups")];
        var grpMap = groupsSeq.Children
            .OfType<YamlDotNet.RepresentationModel.YamlMappingNode>()
            .Single(m => ((YamlDotNet.RepresentationModel.YamlScalarNode)m.Children[new YamlDotNet.RepresentationModel.YamlScalarNode("name")]).Value == "Streaming");
        var yamlMembers = ((YamlDotNet.RepresentationModel.YamlSequenceNode)grpMap.Children[new YamlDotNet.RepresentationModel.YamlScalarNode("proxies")])
            .Children
            .OfType<YamlDotNet.RepresentationModel.YamlScalarNode>()
            .Select(s => s.Value)
            .ToList();

        Assert.Equal(
            [AppConstants.AutoGroup, AppConstants.SmartGroup, AppConstants.FallbackGroup, "🇭🇰 HK 01", "🇯🇵 JP 01", "🇸🇬 SG 01", AppConstants.ProxyGroup, "DIRECT", "REJECT"],
            yamlMembers);
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }
}
