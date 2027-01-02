using System.Net;
using System.Net.Sockets;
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

public sealed class ParsersAndConverterTests : IDisposable
{
    private static readonly string[] ReservedOutboundNamesUpper = ["DIRECT", "GLOBAL", "REJECT"];
    private static readonly string[] ExtraUtlsFingerprints = ["chrome", "ios", "random", "randomized"];
    private static readonly string?[] ExpectedHaloUdpRelayModes = ["stream", "h2", "native", "auto", "tcp", "invalid-mode", "native"];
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
        var vlessLink = "vless://11111111-2222-3333-4444-555555555555@jp.example.com:443?security=reality&sni=www.microsoft.com&fp=chrome&pbk=PUBKEY123&sid=abcd&type=tcp&flow=xtls-rprx-vision&packetEncoding=xudp#JP%20VLESS";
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
        Assert.Equal("chrome", parsed.Nodes[1].ClientFingerprint);
        Assert.Equal("xudp", parsed.Nodes[1].PacketEncoding);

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
    public async Task RealFletchBinary_ValidatesAllGeneratedConfigsWithVlessRealityAndRunsLiveApiCleanly()
    {
        var store = new AppStore(_tempDir);
        using var core = new CoreManager(store);
        var binPath = core.ResolveBinaryPath();
        Assert.NotNull(binPath);
        Assert.True(File.Exists(binPath));
        Assert.True(core.EnsureAndCheckGeoData());

        var profile = new HydratedSubscription
        {
            Id = "live-sub",
            Name = "Live Test Profile",
            Format = "clash",
            Nodes =
            [
                new ProxyNode
                {
                    Name = "HK Reality",
                    Type = "vless",
                    Server = "hk.example.com",
                    Port = 443,
                    Uuid = "11111111-2222-3333-4444-555555555555",
                    Tls = true,
                    Servername = "www.microsoft.com",
                    Reality = new RealityOptions { PublicKey = "cHVibGlja2V5MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM", ShortId = "0123" }
                },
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

        // Validate every TUN x StrictRoute x IPv6 x BlockQuic x DNS Override x Strategy x Mode permutation via real fletch.exe --check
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
                KernelSmart = true,
                KernelSmartMode = true,
                HasGeoData = true,
                ExtraRules = ["PROCESS-NAME,chrome.exe,🚀 Proxy"]
            });

            Assert.Contains("HK Reality", built.Yaml);
            Assert.Contains("reality-opts:", built.Yaml);

            var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
            Assert.True(ok, $"fletch --check failed for Tun={sc.Tun}, Strict={sc.StrictRoute}, Ipv6={sc.Ipv6}, BlockQuic={sc.BlockQuic}, DnsOverride={sc.DnsOverride}, Strategy={sc.DnsStrategy}, Mode={sc.Mode}:\n{output}");
        }

        // End-to-end live DartController start/query/stop without touching Windows system proxy
        var liveDir = Path.Combine(_tempDir, "live-ctrl");
        using var ctrl = new DartController(liveDir);
        var mixedPort = GetFreeLoopbackPort();
        var apiPort = GetFreeLoopbackPort();
        ctrl.Store.UpdateSettings(s =>
        {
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

            var (_, built) = await ctrl.BuildCurrentConfigInternalAsync();
            var (ok, output) = await ctrl.Core.ValidateConfigYamlAsync(built.Yaml);
            Assert.True(ok, $"ValidateConfigYamlAsync failed: {output}");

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
        Assert.True(ShareLinkParser.TryParseSingleLink(vlessPlus, out var parsedVless, out _));
        Assert.NotNull(parsedVless);
        Assert.Equal("abc+def+123", parsedVless!.Reality?.PublicKey);
        Assert.True(parsedVless.SkipCertVerify);

        // 2. CoreConfigBuilder emits valid Fletch schemas for http+tls, hysteria2, vless+reality, tuic, anytls,
        //    drops unsupported hysteria v1, aligns ipv6/dns.ipv6, and filters GeoData extra rules
        var hy1 = new ProxyNode { Name = "Hy1 Node", Type = "hysteria", Server = "hy1.example.com", Port = 443, AuthStr = "plain-auth", Up = "50", Down = "200" };
        Assert.False(ProxyProtocolCatalog.IsNodeSupported(hy1, out var hy1Reason));
        Assert.Equal("protocol:hysteria", hy1Reason);

        var profile = new HydratedSubscription
        {
            Id = "audit-sub",
            Name = "Audit Profile",
            Nodes =
            [
                new ProxyNode { Name = "HTTPS Proxy", Type = "http", Server = "proxy.example.com", Port = 443, Tls = true, Username = "u", Password = "p+1" },
                hy1,
                new ProxyNode { Name = "Hy2 Node", Type = "hysteria2", Server = "hy2.example.com", Port = 443, Password = "pw", Up = "50", Down = "200", Servername = "hy2.example.com" },
                new ProxyNode
                {
                    Name = "Reality Node",
                    Type = "vless",
                    Server = "re.example.com",
                    Port = 443,
                    Uuid = "11111111-2222-3333-4444-555555555555",
                    Tls = true,
                    Servername = "www.microsoft.com",
                    Reality = new RealityOptions { PublicKey = "cHVibGlja2V5MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM", ShortId = "0123" }
                },
                new ProxyNode { Name = "TUIC Node", Type = "tuic", Server = "tuic.example.com", Port = 443, Uuid = "11111111-2222-3333-4444-555555555555", Password = "pw", CongestionControl = "cubic" },
                new ProxyNode { Name = "AnyTLS Node", Type = "anytls", Server = "any.example.com", Port = 443, Password = "pw", IdleCheck = "30s", IdleTimeout = "60" }
            ]
        };

        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                EnableIpv6 = false,
                EnableDnsOverride = true,
                DnsStrategy = "ipv6_only",
                EnableTun = false
            },
            HasGeoData = false,
            ExtraRules = ["GEOIP,CN,DIRECT", "SRC-GEOIP,CN,DIRECT", "DOMAIN-SUFFIX,example.org,DIRECT"]
        });

        Assert.DoesNotContain("type: https", built.Yaml);
        Assert.DoesNotContain("Hy1 Node", built.Yaml);
        Assert.Contains("type: hysteria2", built.Yaml);
        Assert.Contains("reality-opts:", built.Yaml);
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

        // Validate generated config against real fletch.exe --check
        var store = new AppStore(_tempDir);
        using var core = new CoreManager(store);
        var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
        Assert.True(ok, $"fletch --check failed for audit schema config:\n{output}");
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
                servername: www.microsoft.com
                reality-opts:
                  public-key: cHVibGlja2V5MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM
                  short-id: 01234567
              - name: RealitySciShortId
                type: vless
                server: reality2.example.com
                port: 443
                uuid: 11111111-2222-3333-4444-555555555555
                tls: true
                servername: www.microsoft.com
                reality-opts:
                  public-key: cHVibGlja2V5MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM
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
            Settings = new AppSettings { MixedPort = 27890, ClashApiPort = 29090, EnableTun = false },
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
        using var core = new CoreManager(store);
        var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
        Assert.True(ok, $"fletch --check failed for deep-audit config:\n{output}");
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
        Assert.All(nodes, n => Assert.DoesNotContain(n.Name.ToUpperInvariant(), ReservedOutboundNamesUpper));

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
        var redactStore = new AppStore(Path.Combine(_tempDir, "redact-protocols"));
        using var redactCore = new CoreManager(redactStore);
        using var redactApi = new ClashApiClient();
        var redactToolbox = new ToolboxService(redactStore, redactCore, redactApi, () => Task.FromResult((new HydratedSubscription(), new BuiltCoreConfig())));
        var redacted = redactToolbox.RedactForExport("anytls://secret@host:443 hy2://pw@host:443 hysteria://tok@host:443");
        Assert.DoesNotContain("secret", redacted);
        Assert.DoesNotContain("pw@host", redacted);
        Assert.DoesNotContain("tok@host", redacted);
    }

    [Fact]
    public async Task DartTunConfig_UsesDartTunDeviceNameFakeIpAndValidatesWithRealFletch()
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
                MixedPort = 27892,
                ClashApiPort = 29092,
                EnableTun = true,
                EnableDnsOverride = false
            },
            HasGeoData = false
        });

        Assert.Contains("device: Dart TUN", built.Yaml);
        Assert.Contains("stack: smoltcp", built.Yaml);
        Assert.Contains("inet4-address:", built.Yaml);
        Assert.Contains("enhanced-mode: fake-ip", built.Yaml);
        Assert.Contains("mtu: 1500", built.Yaml);
        Assert.Contains("find-process-mode: 'off'", built.Yaml);
        Assert.Contains("store-fake-ip: true", built.Yaml);
        Assert.Contains("sniffer:", built.Yaml);
        Assert.Contains("parse-pure-ip: true", built.Yaml);

        var store = new AppStore(_tempDir);
        using var core = new CoreManager(store);
        var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
        Assert.True(ok, $"fletch --check failed for Dart TUN config:\n{output}");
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
        //    sets TUN MTU 1500, sniffer, fast domestic DNS + remote fallback + geosite:cn fake-ip-filter, and validates with real fletch --check!
        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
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
        using var core = new CoreManager(store);
        var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
        Assert.True(ok, $"fletch --check failed for WebRoutingFix config:\n{output}");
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
        using var core = new CoreManager(store);

        // 1. TUN mode with UseProfileDns = true: preserves hosts, private DoH, nameserver-policy, fake-ip-filter,
        //    strips self-loopback udp://127.0.0.1:7874, enforces Dart's ipv6 & safe fake-ip-range, and passes real fletch --check!
        var builtTun = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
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
        Assert.True(okTun, $"fletch --check failed for TUN profile DNS:\n{outTun}");

        // 2. System Proxy mode with UseProfileDns = true: still preserves hosts & private DNS, uses redir-host!
        var builtSysProxy = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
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
        Assert.True(okSys, $"fletch --check failed for SystemProxy profile DNS:\n{outSys}");

        // 3. UseProfileDns = false: ignores profile hosts & private DNS completely and falls back to Dart's built-in DNS
        var builtDisabled = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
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
        Assert.True(okOv, $"fletch --check failed for Override + ProfileHosts:\n{outOv}");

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
            Settings = new AppSettings { EnableTun = true, UseProfileDns = true, EnableDnsOverride = false },
            HasGeoData = true
        });
        Assert.Contains("intranet.corp.local: '10.20.30.40'", builtTargeted.Yaml);
        Assert.Contains("'+.corp.local':", builtTargeted.Yaml);
        Assert.Contains("'10.20.30.53'", builtTargeted.Yaml);
        Assert.Contains("'geosite:gfw,geolocation-!cn':", builtTargeted.Yaml);
        var (okTgt, outTgt) = await core.ValidateConfigYamlAsync(builtTargeted.Yaml);
        Assert.True(okTgt, $"fletch --check failed for targeted profile DNS:\n{outTgt}");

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
    public async Task AirportPrivateDns_HandlesPublicProxyServerNameserver_ProxyServerPolicy_Providers_Schemes_AndRehydration()
    {
        static string Slice(string yaml, string start, string? end = null)
        {
            var n = yaml.Replace("\r\n", "\n");
            var s = n.IndexOf(start, StringComparison.Ordinal);
            var e = end == null ? n.Length : n.IndexOf(end, s + start.Length, StringComparison.Ordinal);
            Assert.True(s > 0 && e > s, $"Missing YAML section '{start}'..'{end}'");
            return n[s..e];
        }

        // 1. Public proxy-server-nameserver + private nameserver/policy + hosts alias + bootstrap policy + scheme normalization + custom node isolation + local :443 DoH
        const string airportYaml = """
            hosts:
              portal.entry.example: portal.real.vendor
            dns:
              enable: true
              default-nameserver: [223.5.5.5, 119.29.29.29]
              proxy-server-nameserver: [223.5.5.5, 'https://doh.pub/dns-query']
              nameserver: ['h3://iqsjp.com:44443/dns-query/uuid-1111', 'HTTPS://backup-doh.vendor.example/dns-query', 'quic://unsupported.vendor.example:853', 'https://127.0.0.1/dns-query']
              nameserver-policy:
                '+.emby.vendor.example': ['https://iqsjp.com:44443/dns-query/uuid-1111', 223.5.5.5]
                '+.dns-boot.example': '198.51.100.53'
                '+.boot-nodes.example': 'https://ns1.dns-boot.example:44443/dns-query'
                '+.self-dns.example': 'https://ns.self-dns.example:44443/dns-query'
              proxy-server-nameserver-policy: { '+.special.vendor.sbs': ['https://priv-policy.vendor.example:44443/dns-query/uuid-2222', 223.5.5.5] }
            proxies:
              - { name: HK-Main, type: trojan, server: node1.vendor.sbs, port: 443, password: secret }
              - { name: HK-Special, type: trojan, server: edge.special.vendor.sbs, port: 443, password: secret }
            rules: ['DOMAIN-SUFFIX,emby.vendor.example,DIRECT', 'MATCH,🚀 Proxy']
            """;

        var parsed = SubscriptionService.ParseContent(airportYaml);
        Assert.True(parsed.ClashDns!.ProxyServerNameserverPolicy.ContainsKey("+.special.vendor.sbs"));
        var (fastHosts, fastDns) = ClashYamlParser.ParseHostsAndDns(airportYaml);
        Assert.Equal(["portal.real.vendor"], fastHosts["portal.entry.example"]);
        Assert.True(fastDns!.ProxyServerNameserverPolicy.ContainsKey("+.special.vendor.sbs"));

        var sub = new HydratedSubscription
        {
            Id = "airport-priv-dns", Name = "Airport Private DNS", Format = "clash", Raw = airportYaml,
            Nodes = [.. parsed.Nodes, new ProxyNode { Name = "My-Custom-VPS", Type = "trojan", Server = "my-vps.personal.example", Port = 443, Password = "pw", CustomNodeId = "cn-1" }],
            ClashRules = parsed.ClashRules, ClashHosts = parsed.ClashHosts, ClashDns = parsed.ClashDns
        };
        var settings = new AppSettings { EnableTun = true, UseProfileDns = true, EnableDnsOverride = false };
        var built = CoreConfigBuilder.Build(sub, new CoreConfigBuildOptions { Settings = settings, HasGeoData = true });

        foreach (var expected in new[] { "direct-nameserver-follow-policy: true", "https://iqsjp.com:44443/dns-query/uuid-1111#DIRECT",
            "https://backup-doh.vendor.example/dns-query#DIRECT", "https://127.0.0.1/dns-query#DIRECT", "node1.vendor.sbs:",
            "'+.special.vendor.sbs':", "https://priv-policy.vendor.example:44443/dns-query/uuid-2222#DIRECT", "portal.real.vendor:" })
            Assert.Contains(expected, built.Yaml);
        foreach (var forbidden in new[] { "h3://", "HTTPS://", "quic://" }) Assert.DoesNotContain(forbidden, built.Yaml);
        Assert.DoesNotContain("my-vps.personal.example", built.Yaml.Split("proxies:")[0]);

        var fakeSlice = Slice(built.Yaml, "  fake-ip-filter:\n", "  default-nameserver:\n");
        foreach (var f in new[] { "+.emby.vendor.example", "iqsjp.com", "priv-policy.vendor.example", "portal.real.vendor" }) Assert.Contains(f, fakeSlice);
        var psPolicySlice = Slice(built.Yaml, "  proxy-server-nameserver-policy:\n", "  direct-nameserver:\n");
        Assert.Contains("'+.special.vendor.sbs':", psPolicySlice);
        Assert.Contains("'+.emby.vendor.example':", psPolicySlice);
        Assert.DoesNotContain("223.5.5.5", Slice(psPolicySlice, "'+.special.vendor.sbs':", "'+.emby.vendor.example':"));
        Assert.DoesNotContain("223.5.5.5", Slice(psPolicySlice, "'+.emby.vendor.example':", "'+.dns-boot.example':"));
        Assert.Contains("ns.self-dns.example:\n      - '223.5.5.5#DIRECT'", psPolicySlice);
        var nsPolicySlice = Slice(built.Yaml, "  nameserver-policy:\n", "  nameserver:\n");
        Assert.Contains("'+.dns-boot.example':", nsPolicySlice);
        Assert.Contains("198.51.100.53#DIRECT", nsPolicySlice);
        Assert.DoesNotContain("\n    ns1.dns-boot.example:", nsPolicySlice);
        Assert.Contains("\n    ns.self-dns.example:", nsPolicySlice);

        var store = new AppStore(_tempDir);
        using var core = new CoreManager(store);
        var (ok1, out1) = await core.ValidateConfigYamlAsync(built.Yaml);
        Assert.True(ok1, $"fletch --check failed:\n{out1}");

        // 2. proxy-providers uses private DNS as proxy-server-nameserver while pinning standalone custom node to domestic DNS
        const string providerYaml = """
            dns: { enable: true, proxy-server-nameserver: [223.5.5.5], nameserver: ['https://prov-dns.vendor.example:44443/dns-query/uuid-prov'] }
            proxy-providers: { airport_pool: { type: http, url: 'https://example.com/provider.yaml', path: ./providers/airport.yaml, interval: 3600 } }
            rules: ['MATCH,🚀 Proxy']
            """;
        var parsedProv = SubscriptionService.ParseContent(providerYaml);
        var builtProv = CoreConfigBuilder.Build(new HydratedSubscription
        {
            Id = "prov-sub", Name = "Provider Sub", Format = "clash",
            Nodes = [new ProxyNode { Name = "My-VPS", Type = "trojan", Server = "vps.personal.example", Port = 443, Password = "pw", CustomNodeId = "cn-2" }],
            ClashProxyProviders = parsedProv.ClashProxyProviders, ClashRules = parsedProv.ClashRules, ClashDns = parsedProv.ClashDns
        }, new CoreConfigBuildOptions { Settings = new AppSettings { EnableTun = false, UseProfileDns = true }, HasGeoData = true });
        Assert.Contains("https://prov-dns.vendor.example:44443/dns-query/uuid-prov#DIRECT", Slice(builtProv.Yaml, "  proxy-server-nameserver:\n", "  proxy-server-nameserver-policy:\n"));
        Assert.Contains("vps.personal.example:", Slice(builtProv.Yaml, "  proxy-server-nameserver-policy:\n"));
        var (ok2, out2) = await core.ValidateConfigYamlAsync(builtProv.Yaml);
        Assert.True(ok2, $"fletch --check failed for proxy-providers:\n{out2}");

        // 3. One-time schema v1 -> v2 re-hydration from persisted .raw + lightweight GetSubscriptionNameAndRaw
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "schema-rehydrate-sub", Name = "Legacy Schema Sub", Format = "clash",
            Nodes = parsed.Nodes, ClashRules = parsed.ClashRules, ClashDns = new ProfileDnsConfig { Nameserver = ["223.5.5.5"] }, Raw = airportYaml
        }, makeActiveIfNone: true);
        var nameAndRaw = store.GetSubscriptionNameAndRaw("schema-rehydrate-sub");
        Assert.NotNull(nameAndRaw);
        Assert.Equal("Legacy Schema Sub", nameAndRaw!.Value.Name);
        Assert.Equal(airportYaml, nameAndRaw.Value.Raw);
        foreach (var jf in Directory.EnumerateFiles(Path.Combine(_tempDir, "profiles"), "schema-rehydrate-sub*.json"))
            File.WriteAllText(jf, File.ReadAllText(jf).Replace("\"dnsSchemaVersion\":2", "\"dnsSchemaVersion\":0", StringComparison.Ordinal));
        store.TrimMemoryCache();
        Assert.True(store.GetSubscription("schema-rehydrate-sub")!.ClashDns!.ProxyServerNameserverPolicy.ContainsKey("+.special.vendor.sbs"));

        // 4. Route Inspector / DNS Compare effective DNS resolution (including hosts alias -> private DNS)
        foreach (var (host, expectedHost) in new[] { ("node1.vendor.sbs", "iqsjp.com:44443"), ("edge.special.vendor.sbs", "priv-policy.vendor.example:44443"),
            ("play.emby.vendor.example", "iqsjp.com:44443"), ("portal.entry.example", "iqsjp.com:44443") })
        {
            var (dns, detour, priv) = CoreConfigBuilder.DescribeEffectiveDnsForHost(sub, settings, host, "DIRECT");
            Assert.Contains(expectedHost, dns);
            Assert.Equal("DIRECT", detour);
            Assert.Contains(expectedHost, priv);
        }

        // 5. Raw editor line-ending normalization & cluster-safe UTF-16 visual-column helpers
        Assert.Equal("a\nb\nc", SubscriptionService.NormalizeEditorLineEndings("a\r\nb\rc"));
        Assert.Equal("a\nb\n", SubscriptionService.NormalizeEditorLineEndings("a\nb\n"));
        Assert.Equal("", SubscriptionService.NormalizeEditorLineEndings(null));

        const string emojiLine = "  - { name: 🇭🇰 香港⚡️Node👨‍💻🚀, server: a.test }";
        var totalCols = SubscriptionService.MeasureVisualCols(emojiLine);
        Assert.True(totalCols > 30 && totalCols == SubscriptionService.CharOffsetToVisualCol(emojiLine, emojiLine.Length));
        for (var sc = 0; sc <= 40; sc++)
        {
            var sliced = SubscriptionService.SliceVisualCols(emojiLine, sc, 16, out var startChar, out var endChar);
            Assert.Equal(sliced, SubscriptionService.SliceVisualCols(emojiLine, sc, 16));
            Assert.Equal(endChar - startChar, sliced.Length);
            for (var k = 0; k < sliced.Length; k++)
            {
                if (char.IsHighSurrogate(sliced[k])) Assert.True(k + 1 < sliced.Length && char.IsLowSurrogate(sliced[k + 1]), $"Split high surrogate at col={sc}");
                else if (char.IsLowSurrogate(sliced[k])) Assert.True(k > 0 && char.IsHighSurrogate(sliced[k - 1]), $"Split low surrogate at col={sc}");
            }
        }
        Assert.Equal(120, SubscriptionService.SliceVisualCols(new string('x', 40_000), 12_345, 120).Length);

        const string cs = "🇭🇰A👨‍💻B";
        Assert.Equal((4, 5, 10, 11), (SubscriptionService.NextClusterEnd(cs, 0), SubscriptionService.NextClusterEnd(cs, 4), SubscriptionService.NextClusterEnd(cs, 5), SubscriptionService.NextClusterEnd(cs, 10)));
        Assert.Equal((10, 5, 4, 0), (SubscriptionService.PrevClusterStart(cs, 11), SubscriptionService.PrevClusterStart(cs, 10), SubscriptionService.PrevClusterStart(cs, 5), SubscriptionService.PrevClusterStart(cs, 4)));
        Assert.Equal(5, SubscriptionService.VisualColToCharOffset(cs, SubscriptionService.CharOffsetToVisualCol(cs, 5)));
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
        ctrl.Store.UpdateSettings(s =>
        {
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

        // 2. Auto background batch caps across 108 nodes always include the active node
        var manyNodes = Enumerable.Range(1, 108)
            .Select(i => new ProxyNode { Name = $"Node-{i:D3}", Type = "anytls", Server = $"s{i}.example.com", Port = 443 })
            .ToList();
        var manyNames = manyNodes.Select(n => n.Name).ToList();
        var smart = new SmartSelectionEngine();
        smart.UpdateFromKernelInspect(new SmartInspectResponse
        {
            Group = AppConstants.SmartGroup,
            Members = [new SmartMemberTelemetry { Tag = "Node-042", Alive = true, EwmaRttMs = 64, Samples = 4 }]
        });
        Assert.Equal("excellent", smart.GetNodeQualities()["Node-042"].Level);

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
        ctrl.Store.UpdateSettings(s =>
        {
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
            Servername = "us.example.com",
            Reality = new RealityOptions { PublicKey = "cHVibGlja2V5MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM", ShortId = "01ab" }
        };
        var wireguard = new ProxyNode
        {
            Name = "🇩🇪 DE WG",
            Type = "wireguard",
            Server = "de.example.com",
            Port = 51820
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
            Nodes = [hk, jp, sg, reality, wireguard],
            FallbackNodes =
            [
                new FallbackNodeEntry { Name = jp.Name, Fingerprint = ModelFingerprints.NodeFingerprint(jp) },
                new FallbackNodeEntry { Name = hk.Name, Fingerprint = ModelFingerprints.NodeFingerprint(hk) }
            ]
        };

        var builtCustom = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { BlockQuic = false },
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
            Settings = new AppSettings { BlockQuic = false },
            HasGeoData = false
        });
        Assert.Equal([jpRenamed.Name, hk.Name], ExtractFallbackMembers(builtRenamed.Yaml));

        // 3a. Valid VLESS Reality node is natively supported and preserved when selected as custom fallback
        var realityFallback = profile.Clone(includeRaw: false);
        realityFallback.FallbackNodes = [new FallbackNodeEntry { Name = reality.Name, Fingerprint = ModelFingerprints.NodeFingerprint(reality) }];
        var builtRealityFallback = CoreConfigBuilder.Build(realityFallback, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { BlockQuic = false },
            HasGeoData = false
        });
        Assert.Equal([reality.Name], ExtractFallbackMembers(builtRealityFallback.Yaml));

        // 3b. When all custom fallback nodes are unsupported on Fletch (e.g. WireGuard), gracefully falls back to all supported nodes
        var onlyIncompatFallback = profile.Clone(includeRaw: false);
        onlyIncompatFallback.FallbackNodes = [new FallbackNodeEntry { Name = wireguard.Name, Fingerprint = ModelFingerprints.NodeFingerprint(wireguard) }];
        var builtFallbackDefault = CoreConfigBuilder.Build(onlyIncompatFallback, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { BlockQuic = false },
            HasGeoData = false
        });
        Assert.Equal([hk.Name, jp.Name, sg.Name, reality.Name], ExtractFallbackMembers(builtFallbackDefault.Yaml));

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
        Assert.Equal([jp.Name, sg.Name, hk.Name], (ctrl.Store.GetSubscriptionMetadata("fb-live")!.FallbackNodes ?? []).Select(e => e.Name).ToList());

        // Refreshing subscription (FallbackNodes = null) preserves custom Fallback order
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "fb-live",
            Name = "Airport Refreshed",
            Nodes = [hk, jp, sg],
            FallbackNodes = null
        }, makeActiveIfNone: false);
        Assert.Equal([jp.Name, sg.Name, hk.Name], (ctrl.Store.GetSubscriptionMetadata("fb-live")!.FallbackNodes ?? []).Select(e => e.Name).ToList());

        // Remove SG -> [JP, HK]
        await ctrl.RemoveFallbackNodeAsync(sg);
        Assert.Equal([jp.Name, hk.Name], (ctrl.Store.GetSubscriptionMetadata("fb-live")!.FallbackNodes ?? []).Select(e => e.Name).ToList());

        // Backup export & restore preserves custom Fallback order
        var backupFile = Path.Combine(_tempDir, "fb-backup.json");
        ctrl.Backups.ExportBackup(backupFile);
        await ctrl.SetActiveProfileFallbackNodesAsync(null);
        Assert.Empty(ctrl.Store.GetSubscriptionMetadata("fb-live")!.FallbackNodes ?? []);

        var summary = ctrl.Backups.SelectBackupFile(backupFile);
        ctrl.Backups.CommitPreparedRestore(ctrl.Backups.PrepareRestore(summary.Token));
        var reloadedStore = new AppStore(storeDir);
        Assert.Equal([jp.Name, hk.Name], (reloadedStore.GetSubscriptionMetadata("fb-live")!.FallbackNodes ?? []).Select(e => e.Name).ToList());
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

    [Fact]
    public async Task VlessRealityVisionUtlsXudp_ThreePathsClosedLoop_PassesRealFletchCheck()
    {
        const string validPbk = "cHVibGlja2V5MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM";

        // Path 1: Clash YAML subscription with packet-encoding: packetaddr -> normalized to xudp
        var clashYaml = $"""
            proxies:
              - name: YAML-Reality-PacketAddr
                type: vless
                server: yaml.example.com
                port: 443
                uuid: 11111111-2222-3333-4444-555555555555
                network: tcp
                tls: true
                udp: true
                flow: xtls-rprx-vision
                servername: www.microsoft.com
                client-fingerprint: safari
                packet-encoding: packetaddr
                reality-opts:
                  public-key: {validPbk}
                  short-id: 1122
            """;
        var yamlParsed = ClashYamlParser.Parse(clashYaml);
        var yamlNode = Assert.Single(yamlParsed.Nodes);
        Assert.Equal("vless", yamlNode.Type);
        Assert.Equal("xtls-rprx-vision", yamlNode.Flow);
        Assert.Equal("safari", yamlNode.ClientFingerprint);
        Assert.Equal("xudp", yamlNode.PacketEncoding);
        Assert.Equal(validPbk, yamlNode.Reality?.PublicKey);
        Assert.Equal("1122", yamlNode.Reality?.ShortId);
        Assert.NotNull(yamlNode.RawProxy);

        // Path 2: vless:// share link with security=reality + pbk + sid + fp + flow + packetEncoding=xudp
        var shareLink = $"vless://11111111-2222-3333-4444-555555555555@jp.example.com:443?security=reality&sni=www.microsoft.com&fp=firefox&pbk={validPbk}&sid=01ab&type=tcp&flow=xtls-rprx-vision&packetEncoding=xudp#ShareLink-Reality";
        var linkNode = Assert.Single(ShareLinkParser.ParseSubscriptionLinks(shareLink));
        Assert.Null(linkNode.RawProxy);
        Assert.Equal("vless", linkNode.Type);
        Assert.Equal("xtls-rprx-vision", linkNode.Flow);
        Assert.Equal("firefox", linkNode.ClientFingerprint);
        Assert.Equal("xudp", linkNode.PacketEncoding);
        Assert.Equal(validPbk, linkNode.Reality?.PublicKey);
        Assert.Equal("01ab", linkNode.Reality?.ShortId);

        // Path 3: Typed manual/local CustomNodeRecord persisted & reloaded via AppStore
        var storeDir = Path.Combine(_tempDir, "vless-closed-loop");
        var store = new AppStore(storeDir);
        store.SaveCustomNode(new CustomNodeRecord
        {
            Enabled = true,
            Node = new ProxyNode
            {
                Name = "Local-Edge-XUDP",
                Type = "vless",
                Server = "local1.example.com",
                Port = 443,
                Uuid = "11111111-2222-3333-4444-555555555555",
                Network = "tcp",
                Tls = true,
                Udp = true,
                Servername = "www.microsoft.com",
                Flow = "xtls-rprx-vision",
                ClientFingerprint = "edge",
                PacketEncoding = "xudp",
                Reality = new RealityOptions { PublicKey = validPbk, ShortId = "abcd" }
            }
        });
        store.SaveCustomNode(new CustomNodeRecord
        {
            Enabled = true,
            Node = new ProxyNode
            {
                Name = "Local-AutoFp-None",
                Type = "vless",
                Server = "local2.example.com",
                Port = 443,
                Uuid = "11111111-2222-3333-4444-555555555555",
                Network = "tcp",
                Tls = true,
                Udp = true,
                Servername = "www.microsoft.com",
                Flow = "xtls-rprx-vision",
                ClientFingerprint = null,
                PacketEncoding = "none",
                Reality = new RealityOptions { PublicKey = validPbk, ShortId = "ef01" }
            }
        });

        var reloadedStore = new AppStore(storeDir);
        var localNodes = reloadedStore.ListCustomNodes().Select(c => c.Node).ToList();
        Assert.Equal(2, localNodes.Count);
        Assert.Equal("edge", localNodes[0].ClientFingerprint);
        Assert.Equal("xudp", localNodes[0].PacketEncoding);
        Assert.Null(localNodes[1].ClientFingerprint);
        Assert.Equal("none", localNodes[1].PacketEncoding);

        // Also cover remaining UI uTLS fingerprint options (chrome, ios, random, randomized)
        var extraFpNodes = ExtraUtlsFingerprints
            .Select(fp => new ProxyNode
            {
                Name = $"Local-FP-{fp}",
                Type = "vless",
                Server = $"{fp}.example.com",
                Port = 443,
                Uuid = "11111111-2222-3333-4444-555555555555",
                Network = "tcp",
                Tls = true,
                Udp = true,
                Servername = "www.microsoft.com",
                Flow = "xtls-rprx-vision",
                ClientFingerprint = fp,
                PacketEncoding = "xudp",
                Reality = new RealityOptions { PublicKey = validPbk, ShortId = "aa" }
            })
            .ToList();

        var allNodes = new List<ProxyNode> { yamlNode, linkNode };
        allNodes.AddRange(localNodes);
        allNodes.AddRange(extraFpNodes);

        var profile = new HydratedSubscription
        {
            Id = "vless-3path",
            Name = "VLESS 3-Path Closed Loop",
            Format = "clash-yaml",
            Nodes = allNodes
        };

        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { MixedPort = 27898, ClashApiPort = 29098, EnableTun = false, BlockQuic = false },
            Selected = "ShareLink-Reality",
            ClashApiSecret = "testsecret123456",
            HasGeoData = false
        });
        Assert.Equal(allNodes.Count, built.GeneratedNodes);
        Assert.Equal(0, built.DroppedNodes);

        var yamlStream = new YamlDotNet.RepresentationModel.YamlStream();
        yamlStream.Load(new StringReader(built.Yaml));
        var rootMap = (YamlDotNet.RepresentationModel.YamlMappingNode)yamlStream.Documents[0].RootNode;
        var proxiesSeq = (YamlDotNet.RepresentationModel.YamlSequenceNode)rootMap.Children[new YamlDotNet.RepresentationModel.YamlScalarNode("proxies")];

        static string? ScalarOf(YamlDotNet.RepresentationModel.YamlMappingNode m, string key) =>
            m.Children.TryGetValue(new YamlDotNet.RepresentationModel.YamlScalarNode(key), out var v) && v is YamlDotNet.RepresentationModel.YamlScalarNode s ? s.Value : null;

        var byName = proxiesSeq.Children
            .OfType<YamlDotNet.RepresentationModel.YamlMappingNode>()
            .ToDictionary(m => ScalarOf(m, "name")!, StringComparer.Ordinal);

        void AssertProxy(string name, string expectedFp, string expectedPe, string expectedSid)
        {
            Assert.True(byName.TryGetValue(name, out var p), $"Missing proxy '{name}' in built YAML");
            Assert.Equal("vless", ScalarOf(p, "type"));
            Assert.Equal("xtls-rprx-vision", ScalarOf(p, "flow"));
            Assert.Equal(expectedFp, ScalarOf(p, "client-fingerprint"));
            Assert.Equal(expectedPe, ScalarOf(p, "packet-encoding"));
            Assert.True(p.Children.TryGetValue(new YamlDotNet.RepresentationModel.YamlScalarNode("reality-opts"), out var rNode));
            var rMap = Assert.IsType<YamlDotNet.RepresentationModel.YamlMappingNode>(rNode);
            Assert.Equal(validPbk, ScalarOf(rMap, "public-key"));
            Assert.Equal(expectedSid, ScalarOf(rMap, "short-id"));
        }

        AssertProxy("YAML-Reality-PacketAddr", "safari", "xudp", "1122");
        AssertProxy("ShareLink-Reality", "firefox", "xudp", "01ab");
        AssertProxy("Local-Edge-XUDP", "edge", "xudp", "abcd");
        AssertProxy("Local-AutoFp-None", "chrome", "none", "ef01");
        AssertProxy("Local-FP-chrome", "chrome", "xudp", "aa");
        AssertProxy("Local-FP-ios", "ios", "xudp", "aa");
        AssertProxy("Local-FP-random", "random", "xudp", "aa");
        AssertProxy("Local-FP-randomized", "randomized", "xudp", "aa");

        using var core = new CoreManager(reloadedStore);
        var binPath = core.ResolveBinaryPath();
        Assert.NotNull(binPath);
        Assert.True(File.Exists(binPath));
        var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
        Assert.True(ok, $"Real fletch.exe --check failed: {output}");
    }

    [Fact]
    public void HaloProtocol_Keygen_ShareLink_ImportExport_And_Redaction_RoundTrip()
    {
        // 1. Key generator matches fletch keygen halo (32 random bytes -> 43-char unpadded base64url)
        string k1 = CoreConfigBuilder.GenerateHaloKey(), k2 = CoreConfigBuilder.GenerateHaloKey();
        Assert.NotEqual(k1, k2);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", k1);
        Assert.Equal(32, System.Buffers.Text.Base64Url.DecodeFromChars(k1).Length);

        // 2. Minimal halo:// link (portless defaults to 443, defaults omitted on export)
        Assert.True(ShareLinkParser.TryParseSingleLink("halo://k9_A-bc123@example.com#HALO%20Node", out var minNode, out _));
        Assert.NotNull(minNode);
        Assert.Equal(("halo", "example.com", 443, "k9_A-bc123", "auto", "auto", "HALO Node"),
            (minNode!.Type, minNode.Server, minNode.Port, minNode.Password, minNode.Network, minNode.Flow, minNode.Name));
        Assert.Null(minNode.H2Opts);
        Assert.Null(minNode.SkipCertVerify);
        Assert.Null(minNode.UdpRelayMode);
        Assert.True(ShareLinkParser.TryBuildShareLink(minNode, out var minLink));
        Assert.Equal("halo://k9_A-bc123@example.com:443#HALO%20Node", minLink);

        // 3. Full query params, aliases (peer/net/insecure=yes), path+host, IPv6, port-hop-interval, dialer-proxy
        var fullLink = "halo://a%2Fb%3Dc%40d%3Ae@[2001:db8::1]:8443?peer=cdn.example.com&net=h2&flow=halo-cdn" +
                       "&path=%2Fapi%2Fv2&host=a.example.com,b.example.com&alpn=h3,h2&insecure=yes" +
                       "&obfs=salamander&obfs-password=obfs%40pw&port-hop-interval=0&dialer-proxy=HK-Transit#HALO%20CDN";
        Assert.True(ShareLinkParser.TryParseSingleLink(fullLink, out var fullNode, out _));
        Assert.NotNull(fullNode);
        Assert.Equal(("2001:db8::1", 8443, "a/b=c@d:e", "cdn.example.com", "h2", "halo-cdn", "/api/v2", 0, "HK-Transit"),
            (fullNode!.Server, fullNode.Port, fullNode.Password, fullNode.Servername, fullNode.Network, fullNode.Flow,
             fullNode.H2Opts?.Path, fullNode.PortHopInterval, fullNode.DialerProxy));
        Assert.Equal(["a.example.com", "b.example.com"], fullNode.H2Opts?.Host);
        Assert.Equal(["h3", "h2"], fullNode.Alpn);
        Assert.True(fullNode.SkipCertVerify);
        Assert.Equal(("salamander", "obfs@pw"), (fullNode.Obfs, fullNode.ObfsPassword));

        Assert.True(ShareLinkParser.TryBuildShareLink(fullNode, out var exported));
        Assert.Contains("sni=cdn.example.com", exported);
        Assert.Contains("type=h2&flow=halo-cdn", exported);
        Assert.Contains("path=%2Fapi%2Fv2", exported);
        Assert.Contains("insecure=1", exported);
        Assert.Contains("obfs=salamander&obfs-password=obfs%40pw", exported);
        Assert.Contains("port-hop-interval=0", exported);
        Assert.True(ShareLinkParser.TryParseSingleLink(exported, out var reparsed, out _));
        Assert.NotNull(reparsed);
        Assert.Equal((fullNode.Password, fullNode.Server, fullNode.Port, fullNode.Servername, fullNode.Network,
            fullNode.Flow, fullNode.H2Opts?.Path, fullNode.Obfs, fullNode.ObfsPassword, fullNode.PortHopInterval, fullNode.DialerProxy),
            (reparsed!.Password, reparsed.Server, reparsed.Port, reparsed.Servername, reparsed.Network,
             reparsed.Flow, reparsed.H2Opts?.Path, reparsed.Obfs, reparsed.ObfsPassword, reparsed.PortHopInterval, reparsed.DialerProxy));
        Assert.Equal(fullNode.H2Opts!.Host, reparsed.H2Opts?.Host);
        Assert.Equal(fullNode.Alpn, reparsed.Alpn);
        Assert.True(reparsed.SkipCertVerify);

        // 4. flow=halo-cdn without type defaults network to h2; stray host without path omits h2-opts; allowInsecure=yes works
        Assert.True(ShareLinkParser.TryParseSingleLink("halo://secret@cdn.test:443?flow=halo-cdn&host=ignored.test&allowInsecure=yes#CdnAuto", out var cdnAuto, out _));
        Assert.NotNull(cdnAuto);
        Assert.Equal(("h2", "halo-cdn", true), (cdnAuto!.Network, cdnAuto.Flow, cdnAuto.SkipCertVerify == true));
        Assert.Null(cdnAuto.H2Opts);
        Assert.True(ShareLinkParser.TryBuildShareLink(cdnAuto, out var cdnAutoLink));
        Assert.DoesNotContain("path=", cdnAutoLink);
        Assert.DoesNotContain("host=", cdnAutoLink);

        // 5. Missing password rejected; base64 halo:// subscription decoded; redaction strips credentials; provider stub supported
        Assert.False(ShareLinkParser.TryParseSingleLink("halo://@example.com:443#NoPass", out var noPassNode, out _));
        Assert.Null(noPassNode);
        var subParsed = SubscriptionService.ParseContent(Convert.ToBase64String(Encoding.UTF8.GetBytes($"halo://{k1}@sub.example.com:443#B64-HALO\n")));
        Assert.Equal(("links", "halo", k1), (subParsed.Format, Assert.Single(subParsed.Nodes).Type, subParsed.Nodes[0].Password));
        var haloRedactStore = new AppStore(Path.Combine(_tempDir, "redact-halo"));
        using var haloRedactCore = new CoreManager(haloRedactStore);
        using var haloRedactApi = new ClashApiClient();
        var haloRedactToolbox = new ToolboxService(haloRedactStore, haloRedactCore, haloRedactApi, () => Task.FromResult((new HydratedSubscription(), new BuiltCoreConfig())));
        var redacted = haloRedactToolbox.RedactForExport($"connect halo://{k1}@sub.example.com:443?sni=sub.example.com#H done");
        Assert.Contains("halo://<redacted>", redacted);
        Assert.DoesNotContain(k1, redacted);
        Assert.Equal("HALO", "Halo".ToUpperInvariant());
        var provStub = new ProxyNode { Name = "Provider-HALO", Type = "halo", Server = "prov", Port = 443, ProviderName = "prov" };
        Assert.True(ProxyProtocolCatalog.IsNodeSupported(provStub, out _));
        Assert.False(ShareLinkParser.TryBuildShareLink(provStub, out _));

        // 6. udp-relay-mode share-link import/export, aliases, auto omission, and rejection
        Assert.Equal(("auto", "quic", "quic", "stream", "stream", "stream", "auto"),
            (ProxyProtocolCatalog.NormalizeHaloUdpRelayMode(null), ProxyProtocolCatalog.NormalizeHaloUdpRelayMode("quic"),
             ProxyProtocolCatalog.NormalizeHaloUdpRelayMode("native"), ProxyProtocolCatalog.NormalizeHaloUdpRelayMode("stream"),
             ProxyProtocolCatalog.NormalizeHaloUdpRelayMode("h2"), ProxyProtocolCatalog.NormalizeHaloUdpRelayMode("tcp"),
             ProxyProtocolCatalog.NormalizeHaloUdpRelayMode("auto")));
        Assert.True(ShareLinkParser.TryParseSingleLink("halo://secret@edge.test:443?udp-relay-mode=stream#UmStream", out var umStream, out _));
        Assert.Equal("stream", umStream!.UdpRelayMode);
        Assert.True(ShareLinkParser.TryBuildShareLink(umStream, out var umStreamLink));
        Assert.Contains("udp-relay-mode=stream", umStreamLink);
        Assert.True(ShareLinkParser.TryParseSingleLink(umStreamLink, out var umStreamReparsed, out _));
        Assert.Equal("stream", umStreamReparsed!.UdpRelayMode);

        Assert.True(ShareLinkParser.TryParseSingleLink("halo://secret@edge.test:443?udp_relay_mode=quic#UmQuic", out var umQuic, out _));
        Assert.Equal("quic", umQuic!.UdpRelayMode);
        Assert.True(ShareLinkParser.TryBuildShareLink(umQuic, out var umQuicLink));
        Assert.Contains("udp-relay-mode=quic", umQuicLink);
        Assert.True(ShareLinkParser.TryParseSingleLink(umQuicLink, out var umQuicReparsed, out _));
        Assert.Equal("quic", umQuicReparsed!.UdpRelayMode);

        Assert.True(ShareLinkParser.TryParseSingleLink("halo://secret@edge.test:443?udp-relay-mode=h2#UmH2", out var umH2, out _));
        Assert.Equal("stream", umH2!.UdpRelayMode);
        Assert.True(ShareLinkParser.TryParseSingleLink("halo://secret@edge.test:443?udp_relay_mode=tcp#UmTcp", out var umTcp, out _));
        Assert.Equal("stream", umTcp!.UdpRelayMode);
        Assert.True(ShareLinkParser.TryParseSingleLink("halo://secret@edge.test:443?udp-relay-mode=native#UmNative", out var umNative, out _));
        Assert.Equal("quic", umNative!.UdpRelayMode);

        Assert.True(ShareLinkParser.TryParseSingleLink("halo://secret@edge.test:443?udp-relay-mode=auto#UmAuto", out var umAuto, out _));
        Assert.Equal("auto", umAuto!.UdpRelayMode);
        Assert.True(ShareLinkParser.TryBuildShareLink(umAuto, out var umAutoLink));
        Assert.DoesNotContain("udp-relay-mode", umAutoLink);

        Assert.True(ShareLinkParser.TryParseSingleLink("halo://secret@edge.test:443?udp-relay-mode=invalid-mode#UmBad", out var umBad, out _));
        Assert.Equal("invalid-mode", umBad!.UdpRelayMode);
        Assert.False(ProxyProtocolCatalog.IsNodeSupported(umBad, out var umBadReason));
        Assert.Equal("halo-udp-relay-mode:invalid-mode", umBadReason);
        Assert.Equal("HALO UDP (invalid-mode)", CoreConfigBuilder.FormatCompatibilityReason(umBadReason, true));
        Assert.False(ShareLinkParser.TryBuildShareLink(umBad, out _));

        Assert.True(ShareLinkParser.TryParseSingleLink("halo://secret@edge.test:443?flow=halo-cdn&udp-relay-mode=quic#UmCdnQuic", out var umCdnQuic, out _));
        Assert.False(ProxyProtocolCatalog.IsNodeSupported(umCdnQuic!, out var umCdnReason));
        Assert.Equal("halo-cdn-transport", umCdnReason);
        Assert.False(ShareLinkParser.TryBuildShareLink(umCdnQuic, out _));

        // 7. ?network= & ?udp-mode= / ?udp_mode= share-link aliases, redundant export omission, and unified display feature tags
        Assert.True(ShareLinkParser.TryParseSingleLink("halo://secret@edge.test:443?network=h2&udp-mode=stream#NetH2", out var netH2, out _));
        Assert.True(ShareLinkParser.TryParseSingleLink("halo://secret@edge.test:443?network=tcp&flow=halo-splice&udp_mode=stream#NetTcp", out var netTcp, out _));
        Assert.True(ShareLinkParser.TryParseSingleLink("halo://secret@edge.test:443?network=h3&udp_mode=quic#NetH3", out var netH3, out _));
        Assert.Equal(("h2", "stream"), (netH2!.Network, netH2.UdpRelayMode));
        Assert.Equal(("tcp", "halo-splice", "stream"), (netTcp!.Network, netTcp.Flow, netTcp.UdpRelayMode));
        Assert.Equal(("quic", "quic"), (netH3!.Network, netH3.UdpRelayMode));
        Assert.True(ShareLinkParser.TryBuildShareLink(netH2, out var netH2Link));
        Assert.True(ShareLinkParser.TryBuildShareLink(netTcp, out var netTcpLink));
        Assert.True(ShareLinkParser.TryBuildShareLink(netH3, out var netH3Link));
        Assert.Equal("halo://secret@edge.test:443?type=h2#NetH2", netH2Link);
        Assert.Equal("halo://secret@edge.test:443?type=tcp#NetTcp", netTcpLink);
        Assert.Equal("halo://secret@edge.test:443?type=quic&udp-relay-mode=quic#NetH3", netH3Link);

        Assert.Equal(["AUTO"], CoreConfigBuilder.GetHaloFeatureTags(minNode));
        Assert.Equal(["AUTO", "UDP-STREAM"], CoreConfigBuilder.GetHaloFeatureTags(umStream));
        Assert.Equal(["AUTO", "UDP-QUIC"], CoreConfigBuilder.GetHaloFeatureTags(umQuic));
        Assert.Equal(["AUTO", "SPLICE"], CoreConfigBuilder.GetHaloFeatureTags(
            new ProxyNode { Type = "halo", Password = "p", Server = "1.2.3.4", Port = 443, Network = "auto", Flow = "halo-splice" }));
        Assert.Equal(["QUIC"], CoreConfigBuilder.GetHaloFeatureTags(
            new ProxyNode { Type = "halo", Password = "p", Server = "1.2.3.4", Port = 443, Network = "quic" }));
        Assert.Equal(["QUIC", "UDP-QUIC"], CoreConfigBuilder.GetHaloFeatureTags(netH3));
        Assert.Equal(["QUIC", "UDP-STREAM"], CoreConfigBuilder.GetHaloFeatureTags(
            new ProxyNode { Type = "halo", Password = "p", Server = "1.2.3.4", Port = 443, Network = "quic", UdpRelayMode = "stream" }));
        Assert.Equal(["H2"], CoreConfigBuilder.GetHaloFeatureTags(netH2));
        Assert.Equal(["H2", "CDN"], CoreConfigBuilder.GetHaloFeatureTags(cdnAuto));
        Assert.Equal(["TCP"], CoreConfigBuilder.GetHaloFeatureTags(netTcp));
        Assert.Equal(["AUTO"], CoreConfigBuilder.GetHaloFeatureTags(
            new ProxyNode { Type = "halo", Password = "p", Server = "1.2.3.4", Port = 443, Network = "auto", UdpRelayMode = "stream", Udp = false }));
        var rawYamlHalo = ClashYamlParser.Parse("proxies:\n  - { name: Y, type: halo, server: 1.2.3.4, port: 443, password: p, flow: cdn }\n").Nodes[0];
        Assert.Equal(["H2", "CDN"], CoreConfigBuilder.GetHaloFeatureTags(rawYamlHalo));
    }

    [Fact]
    public void HaloProtocol_YamlParseEmit_CompatibilityBoundary_RelayChaining_And_StorePersistence()
    {
        const string yaml = """
            proxies:
              - { name: HALO-Yaml-Default, type: halo, server: h1.example.com, port: 443, password: 123456, port-hop-interval: 45, h2-opts: { path: "" } }
              - { name: HALO-Yaml-CDN, type: halo, server: h2.example.com, port: 443, password: "cdn-secret", sni: cdn.example.com, network: h2, flow: halo-cdn, skip-cert-verify: true, h2-opts: { path: "/custom/path", host: [cdn.example.com] } }
              - { name: HALO-Relay-Landing, type: halo, server: land.example.com, port: 443, password: "land-secret", dialer-proxy: HALO-Yaml-Default }
            proxy-groups:
              - { name: Explicit-HALO-Relay, type: relay, proxies: [HALO-Yaml-Default, HALO-Yaml-CDN] }
            rules:
              - MATCH,Explicit-HALO-Relay
            """;
        var parsed = ClashYamlParser.Parse(yaml);
        Assert.True(parsed.IsClash);
        Assert.Equal(3, parsed.Nodes.Count);
        Assert.Equal(("123456", 45, (string?)null), (parsed.Nodes[0].Password, parsed.Nodes[0].PortHopInterval, parsed.Nodes[0].H2Opts?.Path));
        Assert.Equal(("/custom/path", "HALO-Yaml-Default"), (parsed.Nodes[1].H2Opts?.Path, parsed.Nodes[2].DialerProxy));
        Assert.Equal(["cdn.example.com"], parsed.Nodes[1].H2Opts?.Host);

        var typedSplice = new ProxyNode
        {
            Name = "HALO-Typed-Splice", Type = "halo", Server = "splice.example.com", Port = 443,
            Password = "plainKeyNoSpecials", Network = "auto", Flow = "halo-splice", UdpRelayMode = "stream", Udp = true,
            PortHopInterval = 0, Obfs = "salamander", ObfsPassword = "obfsKeyValue"
        };
        var badUdpMode = new ProxyNode { Name = "Bad-UdpMode", Type = "halo", Server = "a.com", Port = 443, Password = "p", UdpRelayMode = "invalid-mode" };
        var badCdnUdp = new ProxyNode { Name = "Bad-CdnUdpQuic", Type = "halo", Server = "a.com", Port = 443, Password = "p", Flow = "halo-cdn", Network = "h2", UdpRelayMode = "quic" };
        Assert.False(ProxyProtocolCatalog.IsNodeSupported(badUdpMode, out var badUdpReason));
        Assert.Equal("halo-udp-relay-mode:invalid-mode", badUdpReason);
        Assert.Equal("HALO UDP (invalid-mode)", CoreConfigBuilder.FormatCompatibilityReason(badUdpReason, false));
        Assert.False(ProxyProtocolCatalog.IsNodeSupported(badCdnUdp, out var badCdnUdpReason));
        Assert.Equal("halo-cdn-transport", badCdnUdpReason);

        var profile = new HydratedSubscription
        {
            Id = "halo-closed-loop", Name = "HALO Loop", Format = "clash",
            Nodes = [.. parsed.Nodes, typedSplice,
                new ProxyNode { Name = "Socks-Via-HALO", Type = "socks5", Server = "10.0.0.5", Port = 1080, DialerProxy = "HALO-Typed-Splice" },
                new ProxyNode { Name = "Bad-NoPass", Type = "halo", Server = "a.com", Port = 443 },
                new ProxyNode { Name = "Bad-Flow", Type = "halo", Server = "a.com", Port = 443, Password = "p", Flow = "unknown-flow" },
                new ProxyNode { Name = "Bad-Net", Type = "halo", Server = "a.com", Port = 443, Password = "p", Network = "ws" },
                new ProxyNode { Name = "Bad-CdnQuic", Type = "halo", Server = "a.com", Port = 443, Password = "p", Flow = "halo-cdn", Network = "quic" },
                new ProxyNode { Name = "Bad-Obfs", Type = "halo", Server = "a.com", Port = 443, Password = "p", Obfs = "salamander" },
                badUdpMode, badCdnUdp],
            PolicyGroups = parsed.PolicyGroups, ClashRules = parsed.Rules
        };
        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions { Settings = new AppSettings { BlockQuic = false }, HasGeoData = false });
        Assert.Equal((5, 7), (built.GeneratedNodes, built.IncompatibleNodes));
        foreach (var r in (string[])["halo-password-missing", "halo-flow:unknown-flow", "halo-network:ws", "halo-cdn-transport", "halo-udp-relay-mode:invalid-mode", "halo-obfs-invalid"])
            Assert.Contains(r, built.IncompatibleReasons);
        foreach (var tok in (string[])["type: halo", "password: \"123456\"", "password: \"plainKeyNoSpecials\"", "udp-relay-mode: stream", "obfs: salamander",
            "obfs-password: \"obfsKeyValue\"", "port-hop-interval: 0", "path: /custom/path",
            "name: HALO-Relay-Landing\n    type: relay", "name: Socks-Via-HALO\n    type: relay", "name: Explicit-HALO-Relay\n    type: relay"])
            Assert.Contains(tok, built.Yaml);

        var ys = new YamlDotNet.RepresentationModel.YamlStream(); ys.Load(new StringReader(built.Yaml));
        var root = (YamlDotNet.RepresentationModel.YamlMappingNode)ys.Documents[0].RootNode;
        var proxies = ((YamlDotNet.RepresentationModel.YamlSequenceNode)root.Children[new YamlDotNet.RepresentationModel.YamlScalarNode("proxies")])
            .Children.OfType<YamlDotNet.RepresentationModel.YamlMappingNode>()
            .ToDictionary(m => ((YamlDotNet.RepresentationModel.YamlScalarNode)m.Children[new YamlDotNet.RepresentationModel.YamlScalarNode("name")]).Value!, StringComparer.Ordinal);
        Assert.False(proxies["HALO-Yaml-Default"].Children.ContainsKey(new YamlDotNet.RepresentationModel.YamlScalarNode("h2-opts")));
        Assert.False(proxies["HALO-Typed-Splice"].Children.ContainsKey(new YamlDotNet.RepresentationModel.YamlScalarNode("h2-opts")));
        Assert.True(proxies["HALO-Yaml-CDN"].Children.ContainsKey(new YamlDotNet.RepresentationModel.YamlScalarNode("h2-opts")));

        // Multi-core boundary: SupportsHalo = false filters HALO nodes
        var nonHalo = CoreConfigBuilder.Build(new HydratedSubscription
        {
            Id = "non-fletch", Name = "NonFletch", Format = "custom",
            Nodes = [typedSplice, new ProxyNode { Name = "Direct-Socks", Type = "socks5", Server = "10.0.0.1", Port = 1080 }]
        }, new CoreConfigBuildOptions { Settings = new AppSettings { BlockQuic = false }, HasGeoData = false, SupportsHalo = false });
        Assert.Equal((1, 1), (nonHalo.GeneratedNodes, nonHalo.IncompatibleNodes));
        Assert.Contains("halo-core-unsupported", nonHalo.IncompatibleReasons);
        Assert.DoesNotContain("type: halo", nonHalo.Yaml);
        Assert.Contains("Fletch", CoreConfigBuilder.FormatCompatibilityReason("halo-core-unsupported", true));
        Assert.Contains("Fletch", CoreConfigBuilder.FormatCompatibilityReason("halo-core-unsupported", false));

        // Store & Backup persistence round-trip
        var storeDir = Path.Combine(_tempDir, "halo-store");
        var store = new AppStore(storeDir);
        var saved = store.SaveCustomNode(new CustomNodeRecord { Node = typedSplice });
        var reloaded = new AppStore(storeDir).GetCustomNode(saved.Id);
        Assert.Equal(("halo", "halo-splice", "auto", "stream", 0, "salamander", "obfsKeyValue"),
            (reloaded!.Node.Type, reloaded.Node.Flow, reloaded.Node.Network, reloaded.Node.UdpRelayMode, reloaded.Node.PortHopInterval, reloaded.Node.Obfs, reloaded.Node.ObfsPassword));
        Assert.Throws<ArgumentException>(() => store.SaveCustomNode(new CustomNodeRecord { Node = badUdpMode }));
        Assert.Throws<ArgumentException>(() => store.SaveCustomNode(new CustomNodeRecord { Node = badCdnUdp }));
        var bakPath = Path.Combine(_tempDir, "halo-bak.json");
        new BackupService(store, new ProfileHistoryStore(storeDir)).ExportBackup(bakPath);
        var restoreDir = Path.Combine(_tempDir, "halo-restore");
        var restoreStore = new AppStore(restoreDir);
        var restoreSvc = new BackupService(restoreStore, new ProfileHistoryStore(restoreDir));
        restoreSvc.CommitPreparedRestore(restoreSvc.PrepareRestore(restoreSvc.SelectBackupFile(bakPath).Token));
        var restored = restoreStore.GetCustomNode(saved.Id);
        Assert.Equal((0, "halo-splice", "stream"), (restored!.Node.PortHopInterval, restored.Node.Flow, restored.Node.UdpRelayMode));
    }

    [Fact]
    public void HaloProtocol_KernelAliases_Fallbacks_And_BareYamlImport()
    {
        // 1. Fletch short aliases (flow: splice|cdn, network: h3), path:"/" omission, ws-opts/http-opts fallbacks
        const string yaml = """
            proxies:
              - { name: H3-Splice, type: halo, server: h3.example.com, port: 443, password: "k1", network: h3, flow: splice, h2-opts: { path: "/" } }
              - { name: Cdn-Short, type: halo, server: cdn.example.com, port: 443, password: "k2", flow: cdn, http-opts: { path: ["/api/http"] } }
              - { name: Ws-Fallback, type: halo, server: 35.213.25.240, port: 443, password: "k3", ws-opts: { path: "/api/ws", headers: { Host: www.microsoft.com } } }
              - { name: Bad-CdnH3, type: halo, server: bad.example.com, port: 443, password: "k4", flow: cdn, network: h3 }
            """;
        var parsed = ClashYamlParser.Parse(yaml);
        Assert.Equal(4, parsed.Nodes.Count);
        Assert.True(ProxyProtocolCatalog.IsNodeSupported(parsed.Nodes[0], out _));
        Assert.True(ProxyProtocolCatalog.IsNodeSupported(parsed.Nodes[1], out _));
        Assert.True(ProxyProtocolCatalog.IsNodeSupported(parsed.Nodes[2], out _));
        Assert.False(ProxyProtocolCatalog.IsNodeSupported(parsed.Nodes[3], out var cdnReason));
        Assert.Equal("halo-cdn-transport", cdnReason);
        Assert.Null(parsed.Nodes[0].H2Opts);
        Assert.Equal("/api/http", parsed.Nodes[1].H2Opts?.Path);
        Assert.Equal(("www.microsoft.com", "/api/ws"), (parsed.Nodes[2].Servername, parsed.Nodes[2].H2Opts?.Path));

        var built = CoreConfigBuilder.Build(new HydratedSubscription { Id = "alias", Name = "Alias", Format = "clash", Nodes = parsed.Nodes },
            new CoreConfigBuildOptions { Settings = new AppSettings { BlockQuic = false }, HasGeoData = false });
        Assert.Equal((3, 1), (built.GeneratedNodes, built.IncompatibleNodes));
        Assert.Contains("network: quic", built.Yaml);
        Assert.Contains("flow: halo-splice", built.Yaml);
        Assert.Contains("flow: halo-cdn", built.Yaml);
        Assert.DoesNotContain("path: /\"", built.Yaml);

        // 2. Share link short aliases (type=h3, flow=splice/cdn) and path=/ ignored
        Assert.True(ShareLinkParser.TryParseSingleLink("halo://secret@1.2.3.4:443?type=h3&flow=splice&path=/&sni=www.bing.com#Alias", out var linkAlias, out _));
        Assert.NotNull(linkAlias);
        Assert.Equal(("quic", "halo-splice", "www.bing.com", (string?)null),
            (linkAlias!.Network, linkAlias.Flow, linkAlias.Servername, linkAlias.H2Opts?.Path));
        Assert.True(ShareLinkParser.TryParseSingleLink("halo://secret@1.2.3.4:443?flow=cdn#Cdn", out var linkCdn, out _));
        Assert.Equal(("h2", "halo-cdn"), (linkCdn!.Network, linkCdn.Flow));

        // 3. Bare YAML proxy snippet paste without top-level `proxies:` header (sequence item & bare mapping)
        const string bareSeq = """
              - name: GCP-Tokyo
                type: halo
                server: 35.213.25.240
                port: 443
                password: "secret"
                sni: www.microsoft.com
                alpn:
                  - h3
            """;
        var seqNodes = ShareLinkParser.ParseCustomNodeBatchInput(bareSeq);
        Assert.Single(seqNodes);
        Assert.Equal(("GCP-Tokyo", "halo", "35.213.25.240", 443, "www.microsoft.com"),
            (seqNodes[0].Name, seqNodes[0].Type, seqNodes[0].Server, seqNodes[0].Port, seqNodes[0].Servername));
        Assert.Equal(["h3"], seqNodes[0].Alpn);

        const string bareMap = """
                name: Bare-Map
                type: halo
                server: 35.213.25.240
                port: 443
                password: "secret"
                sni: www.bing.com
                h2-opts:
                  path: /api/v1
            """;
        var mapNodes = ShareLinkParser.ParseCustomNodeBatchInput(bareMap);
        Assert.Single(mapNodes);
        Assert.Equal(("Bare-Map", "www.bing.com", "/api/v1"), (mapNodes[0].Name, mapNodes[0].Servername, mapNodes[0].H2Opts?.Path));

        // 4. Clash YAML & bare YAML snippet udp-relay-mode import, alias normalization (h2/tcp -> stream, native -> quic), and YAML emission
        const string umYaml = """
            proxies:
              - { name: UM-Stream, type: halo, server: u1.example.com, port: 443, password: "k1", udp-relay-mode: stream }
              - { name: UM-H2, type: halo, server: u2.example.com, port: 443, password: "k2", udp-relay-mode: h2 }
              - { name: UM-Native, type: halo, server: u3.example.com, port: 443, password: "k3", udp-relay-mode: native }
              - { name: UM-Auto, type: halo, server: u4.example.com, port: 443, password: "k4", udp-relay-mode: auto }
              - { name: UM-SnakeTcp, type: halo, server: u5.example.com, port: 443, password: "k5", udp_relay_mode: tcp }
              - { name: UM-Bad, type: halo, server: u6.example.com, port: 443, password: "k6", udp-relay-mode: invalid-mode }
              - { name: UM-CdnQuic, type: halo, server: u7.example.com, port: 443, password: "k7", flow: halo-cdn, udp-relay-mode: native }
            """;
        var umParsed = ClashYamlParser.Parse(umYaml);
        Assert.Equal(7, umParsed.Nodes.Count);
        Assert.Equal(ExpectedHaloUdpRelayModes,
            umParsed.Nodes.Select(n => n.UdpRelayMode).ToArray());
        Assert.Equal(["stream", "stream", "quic", "auto", "stream"],
            umParsed.Nodes.Take(5).Select(ProxyProtocolCatalog.ExtractHaloUdpRelayMode).ToList());
        Assert.False(ProxyProtocolCatalog.IsNodeSupported(umParsed.Nodes[5], out var umInvalidR));
        Assert.Equal("halo-udp-relay-mode:invalid-mode", umInvalidR);
        Assert.False(ProxyProtocolCatalog.IsNodeSupported(umParsed.Nodes[6], out var umCdnR));
        Assert.Equal("halo-cdn-transport", umCdnR);

        var umBuilt = CoreConfigBuilder.Build(new HydratedSubscription { Id = "um-alias", Name = "UM", Format = "clash", Nodes = umParsed.Nodes },
            new CoreConfigBuildOptions { Settings = new AppSettings { BlockQuic = false }, HasGeoData = false });
        Assert.Equal((5, 2), (umBuilt.GeneratedNodes, umBuilt.IncompatibleNodes));
        Assert.Contains("halo-udp-relay-mode:invalid-mode", umBuilt.IncompatibleReasons);
        Assert.Contains("halo-cdn-transport", umBuilt.IncompatibleReasons);

        var ys = new YamlDotNet.RepresentationModel.YamlStream(); ys.Load(new StringReader(umBuilt.Yaml));
        var root = (YamlDotNet.RepresentationModel.YamlMappingNode)ys.Documents[0].RootNode;
        static string? Scalar(YamlDotNet.RepresentationModel.YamlMappingNode m, string k) =>
            m.Children.TryGetValue(new YamlDotNet.RepresentationModel.YamlScalarNode(k), out var v) && v is YamlDotNet.RepresentationModel.YamlScalarNode s ? s.Value : null;
        var umProxies = ((YamlDotNet.RepresentationModel.YamlSequenceNode)root.Children[new YamlDotNet.RepresentationModel.YamlScalarNode("proxies")])
            .Children.OfType<YamlDotNet.RepresentationModel.YamlMappingNode>()
            .ToDictionary(m => Scalar(m, "name")!, StringComparer.Ordinal);
        Assert.Equal("stream", Scalar(umProxies["UM-Stream"], "udp-relay-mode"));
        Assert.Equal("stream", Scalar(umProxies["UM-H2"], "udp-relay-mode"));
        Assert.Equal("quic", Scalar(umProxies["UM-Native"], "udp-relay-mode"));
        Assert.Equal("auto", Scalar(umProxies["UM-Auto"], "udp-relay-mode"));
        Assert.Equal("stream", Scalar(umProxies["UM-SnakeTcp"], "udp-relay-mode"));
        Assert.Null(Scalar(umProxies["UM-SnakeTcp"], "udp_relay_mode"));

        const string bareUmSnippet = """
              - name: Bare-Stream
                type: halo
                server: 35.213.25.240
                port: 443
                password: "secret"
                udp-relay-mode: stream
              - name: Bare-H2
                type: halo
                server: 35.213.25.241
                port: 443
                password: "secret"
                udp-relay-mode: h2
              - name: Bare-Native
                type: halo
                server: 35.213.25.242
                port: 443
                password: "secret"
                udp_relay_mode: native
              - name: Bare-Auto
                type: halo
                server: 35.213.25.243
                port: 443
                password: "secret"
                udp-relay-mode: auto
            """;
        var bareUmNodes = ShareLinkParser.ParseCustomNodeBatchInput(bareUmSnippet);
        Assert.Equal(4, bareUmNodes.Count);
        Assert.Equal(["stream", "stream", "quic", "auto"],
            bareUmNodes.Select(ProxyProtocolCatalog.ExtractHaloUdpRelayMode).ToList());
    }

    [Fact]
    public async Task TunFakeIpFilter_IncludesSubscriptionNodeDomainsUnderDnsOverride_AndExcludesCustomDomains()
    {
        var profile = new HydratedSubscription
        {
            Id = "tun-fakeip-custom",
            Name = "TUN FakeIP Custom",
            Format = "clash-yaml",
            Nodes =
            [
                new ProxyNode
                {
                    CustomNodeId = "cust-halo-1",
                    Name = "Custom-HALO",
                    Type = "halo",
                    Server = "halo-custom.example.com",
                    Port = 443,
                    Password = "secret-key"
                },
                new ProxyNode
                {
                    Name = "Sub-Node",
                    Type = "trojan",
                    Server = "sub-node.example.com",
                    Port = 443,
                    Password = "subpw"
                }
            ],
            ClashRules = ["MATCH,🚀 Proxy"]
        };

        using var core = new CoreManager(new AppStore(Path.Combine(_tempDir, "tun-fakeip-store")));
        foreach (var dnsOverride in new[] { false, true })
        {
            var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
            {
                Settings = new AppSettings
                {
                    MixedPort = 27896,
                    ClashApiPort = 29096,
                    EnableTun = true,
                    TunDnsMode = "fake-ip",
                    EnableDnsOverride = dnsOverride,
                    BlockQuic = false
                },
                HasGeoData = false
            });
            var fakeStart = built.Yaml.IndexOf("  fake-ip-filter:\n", StringComparison.Ordinal);
            var fakeEnd = built.Yaml.IndexOf("  default-nameserver:\n", fakeStart, StringComparison.Ordinal);
            Assert.True(fakeStart > 0 && fakeEnd > fakeStart);
            var fakeSlice = built.Yaml[fakeStart..fakeEnd];
            Assert.Contains("sub-node.example.com", fakeSlice);
            Assert.DoesNotContain("halo-custom.example.com", fakeSlice);
            Assert.Contains("server: halo-custom.example.com", built.Yaml);

            var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
            Assert.True(ok, $"fletch --check failed (EnableDnsOverride={dnsOverride}):\n{output}");
        }
    }

    [Fact]
    public async Task LocalExtraMatchRule_OverridesSubscriptionAndDefault_AndFirstLocalMatchWins()
    {
        const string blockQuic = "AND,((NETWORK,UDP),(DST-PORT,443),(NOT,((GEOSITE,cn)))),REJECT";
        var baseNode = new ProxyNode
        {
            Name = "HK 01",
            Type = "ss",
            Server = "hk.example.com",
            Port = 8388,
            Cipher = "aes-256-gcm",
            Password = "pass"
        };
        var baseGroups = new List<PolicyGroup>
        {
            new() { Name = "Streaming", Type = "select", Members = ["HK 01", "DIRECT"] }
        };
        var subRules = new List<string>
        {
            "DOMAIN-SUFFIX,netflix.com,Streaming",
            $"MATCH,{AppConstants.ProxyGroup}"
        };

        static int IndexOfRule(IReadOnlyList<string> rules, string rule)
        {
            for (var i = 0; i < rules.Count; i++)
                if (string.Equals(rules[i], rule, StringComparison.Ordinal)) return i;
            return -1;
        }

        static void AssertFinalMatchOnlyOnce(BuiltCoreConfig built, string expectedMatch)
        {
            Assert.NotEmpty(built.Rules);
            Assert.Equal(expectedMatch, built.Rules[^1]);
            Assert.Equal(1, built.Rules.Count(r => r.StartsWith("MATCH,", StringComparison.Ordinal)));
            var yamlLines = built.Yaml.Replace("\r\n", "\n")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .ToList();
            var yamlMatches = yamlLines
                .Where(l => l.StartsWith("- MATCH,", StringComparison.Ordinal) || l.StartsWith("- 'MATCH,", StringComparison.Ordinal))
                .ToList();
            Assert.Single(yamlMatches);
            Assert.Contains(expectedMatch, yamlMatches[0]);
            Assert.Contains(expectedMatch, yamlLines[^1]);
        }

        // 1. Non-empty ClashRules: local MATCH,REJECT overrides subscription MATCH,🚀 Proxy while preserving ordering
        var profileWithRules = new HydratedSubscription
        {
            Id = "local-match-sub",
            Name = "Local Match Sub",
            Format = "clash",
            Nodes = [baseNode],
            PolicyGroups = baseGroups,
            ClashRules = [.. subRules]
        };
        var builtReject = CoreConfigBuilder.Build(profileWithRules, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { BlockQuic = true, UseBuiltinRules = false },
            HasGeoData = true,
            ExtraRules = ["DOMAIN-SUFFIX,local.test,DIRECT", "MATCH,REJECT"]
        });
        AssertFinalMatchOnlyOnce(builtReject, "MATCH,REJECT");
        Assert.DoesNotContain($"MATCH,{AppConstants.ProxyGroup}", builtReject.Rules);
        var idxLocal1 = IndexOfRule(builtReject.Rules, "DOMAIN-SUFFIX,local.test,DIRECT");
        var idxQuic1 = IndexOfRule(builtReject.Rules, blockQuic);
        var idxSub1 = IndexOfRule(builtReject.Rules, "DOMAIN-SUFFIX,netflix.com,Streaming");
        Assert.True(idxLocal1 >= 0 && idxQuic1 > idxLocal1 && idxSub1 > idxQuic1 && builtReject.Rules.Count - 1 > idxSub1);

        // 2. Empty ClashRules: local MATCH,DIRECT overrides default MATCH,🚀 Proxy after local/BlockQuic/builtin rules
        var profileEmptyRules = new HydratedSubscription
        {
            Id = "local-match-empty",
            Name = "Local Match Empty",
            Format = "links",
            Nodes = [baseNode],
            ClashRules = []
        };
        var builtEmptyDirect = CoreConfigBuilder.Build(profileEmptyRules, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { BlockQuic = true, UseBuiltinRules = false },
            HasGeoData = true,
            ExtraRules = ["DOMAIN-SUFFIX,local.test,REJECT", "MATCH,DIRECT"]
        });
        AssertFinalMatchOnlyOnce(builtEmptyDirect, "MATCH,DIRECT");
        Assert.DoesNotContain($"MATCH,{AppConstants.ProxyGroup}", builtEmptyDirect.Rules);
        var idxLocal2 = IndexOfRule(builtEmptyDirect.Rules, "DOMAIN-SUFFIX,local.test,REJECT");
        var idxQuic2 = IndexOfRule(builtEmptyDirect.Rules, blockQuic);
        var idxCn2 = IndexOfRule(builtEmptyDirect.Rules, "GEOSITE,cn,DIRECT");
        Assert.True(idxLocal2 >= 0 && idxQuic2 > idxLocal2 && idxCn2 > idxQuic2 && builtEmptyDirect.Rules.Count - 1 > idxCn2);

        // 3. UseBuiltinRules = true with non-empty ClashRules: local MATCH,DIRECT overrides default MATCH,🚀 Proxy
        var builtBuiltinDirect = CoreConfigBuilder.Build(profileWithRules, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { BlockQuic = true, UseBuiltinRules = true },
            HasGeoData = true,
            ExtraRules = ["DOMAIN-SUFFIX,local.test,REJECT", "MATCH,DIRECT"]
        });
        AssertFinalMatchOnlyOnce(builtBuiltinDirect, "MATCH,DIRECT");
        Assert.DoesNotContain("DOMAIN-SUFFIX,netflix.com,Streaming", builtBuiltinDirect.Rules);
        var idxLocal3 = IndexOfRule(builtBuiltinDirect.Rules, "DOMAIN-SUFFIX,local.test,REJECT");
        var idxQuic3 = IndexOfRule(builtBuiltinDirect.Rules, blockQuic);
        var idxCn3 = IndexOfRule(builtBuiltinDirect.Rules, "GEOSITE,cn,DIRECT");
        Assert.True(idxLocal3 >= 0 && idxQuic3 > idxLocal3 && idxCn3 > idxQuic3 && builtBuiltinDirect.Rules.Count - 1 > idxCn3);

        // 4. Multiple MATCH lines in ExtraRules: first local MATCH (MATCH,DIRECT) wins, only one MATCH emitted at the end
        var builtMultiMatch = CoreConfigBuilder.Build(profileWithRules, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { BlockQuic = true, UseBuiltinRules = false },
            HasGeoData = true,
            ExtraRules = ["DOMAIN-SUFFIX,first.test,DIRECT", "MATCH,DIRECT", "DOMAIN-SUFFIX,second.test,REJECT", "MATCH,REJECT"]
        });
        AssertFinalMatchOnlyOnce(builtMultiMatch, "MATCH,DIRECT");
        Assert.DoesNotContain("MATCH,REJECT", builtMultiMatch.Rules);
        Assert.DoesNotContain($"MATCH,{AppConstants.ProxyGroup}", builtMultiMatch.Rules);
        var idxFirst = IndexOfRule(builtMultiMatch.Rules, "DOMAIN-SUFFIX,first.test,DIRECT");
        var idxSecond = IndexOfRule(builtMultiMatch.Rules, "DOMAIN-SUFFIX,second.test,REJECT");
        var idxQuic4 = IndexOfRule(builtMultiMatch.Rules, blockQuic);
        var idxSub4 = IndexOfRule(builtMultiMatch.Rules, "DOMAIN-SUFFIX,netflix.com,Streaming");
        Assert.True(idxFirst >= 0 && idxSecond > idxFirst && idxQuic4 > idxSecond && idxSub4 > idxQuic4
            && builtMultiMatch.Rules.Count - 1 > idxSub4);

        // 5. Validate generated YAML with Fletch binary if installed
        using var core = new CoreManager(new AppStore(Path.Combine(_tempDir, "local-match-store")));
        if (core.ResolveBinaryPath() != null)
        {
            foreach (var (label, yaml) in new[]
            {
                ("non-empty-clashRules", builtReject.Yaml),
                ("empty-clashRules", builtEmptyDirect.Yaml),
                ("useBuiltinRules", builtBuiltinDirect.Yaml),
                ("multi-extra-match", builtMultiMatch.Yaml)
            })
            {
                var (ok, output) = await core.ValidateConfigYamlAsync(yaml);
                Assert.True(ok, $"fletch --check failed for {label}:\n{output}");
            }
        }
    }

    [Fact]
    public async Task ProfileDns_FiltersFallbackFakeIpSelfDnsEndpoints()
    {
        var profile = new HydratedSubscription
        {
            Id = "fallback-fakeip-selfdns",
            Name = "Fallback FakeIP SelfDNS",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK 01", Type = "ss", Server = "node.vendor.example", Port = 8388, Cipher = "aes-256-gcm", Password = "pass" }],
            ClashDns = new ProfileDnsConfig
            {
                DefaultNameserver = ["100.127.0.2", "198.18.0.2", "223.5.5.5"],
                ProxyServerNameserver = ["100.127.9.9:53", "https://private-doh.vendor.example/dns-query"],
                Nameserver = ["udp://100.127.0.53:53", "https://100.127.0.10/dns-query", "https://private-doh.vendor.example/dns-query"],
                NameserverPolicy = new Dictionary<string, List<string>>(StringComparer.Ordinal)
                {
                    ["+.corp.local"] = ["100.127.0.8", "10.0.0.53"],
                    ["+.tail.local"] = ["100.100.100.100"]
                }
            },
            ClashRules = ["MATCH,🚀 Proxy"]
        };

        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { EnableTun = true, UseProfileDns = true, EnableDnsOverride = false },
            HasGeoData = true
        });

        var dnsServersStart = built.Yaml.IndexOf("  default-nameserver:\n", StringComparison.Ordinal);
        var dnsServersEnd = built.Yaml.IndexOf("\nproxies:\n", dnsServersStart, StringComparison.Ordinal);
        Assert.True(dnsServersStart > 0 && dnsServersEnd > dnsServersStart);
        var dnsServersSlice = built.Yaml[dnsServersStart..dnsServersEnd];
        foreach (var selfIp in new[] { "100.127.0.2", "100.127.9.9", "100.127.0.53", "100.127.0.10", "100.127.0.8", "198.18.0.2" })
            Assert.DoesNotContain(selfIp, dnsServersSlice);
        Assert.Contains("https://private-doh.vendor.example/dns-query#DIRECT", dnsServersSlice);
        Assert.Contains("10.0.0.53", dnsServersSlice);
        Assert.Contains("100.100.100.100", dnsServersSlice);

        using var core = new CoreManager(new AppStore(Path.Combine(_tempDir, "fallback-selfdns-store")));
        if (core.ResolveBinaryPath() != null)
        {
            var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
            Assert.True(ok, $"fletch --check failed for fallback self-DNS filter config:\n{output}");
        }
    }

    [Fact]
    public void QrCodeCodec_RoundTripsSupportedProxyLinksAndSubscriptionUrls()
    {
        var vmessJson = """{"v":"2","ps":"HK VMess","add":"hk.example.com","port":"443","id":"11111111-2222-3333-4444-555555555555","aid":"0","scy":"auto","net":"ws","host":"cdn.example.com","path":"/ws","tls":"tls","sni":"sni.example.com"}""";
        var vmessLink = "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(vmessJson));
        var vlessLink = "vless://11111111-2222-3333-4444-555555555555@jp.example.com:443?security=reality&sni=www.microsoft.com&fp=chrome&pbk=PUBKEY123&sid=abcd&type=tcp&flow=xtls-rprx-vision&packetEncoding=xudp#JP%20VLESS";
        var ssCred = Convert.ToBase64String(Encoding.UTF8.GetBytes("2022-blake3-aes-128-gcm:mykey"));
        var ssLink = $"ss://{ssCred}@us.example.com:8388#US%20SS";
        var trojanLink = "trojan://secretpass@sg.example.com:8443?sni=sg.example.com&type=grpc&serviceName=grpc-svc&allowInsecure=1#SG%20Trojan";
        var subUrl = "https://sub.example.com/api/v1/client/subscribe?token=abc123def456&flag=clash";

        var cases = new (string Payload, QrPayloadKind ExpectedKind)[]
        {
            (vlessLink, QrPayloadKind.CustomNodes),
            (vmessLink, QrPayloadKind.CustomNodes),
            (ssLink, QrPayloadKind.CustomNodes),
            (trojanLink, QrPayloadKind.CustomNodes),
            (subUrl, QrPayloadKind.SubscriptionUrl)
        };

        foreach (var (payload, expectedKind) in cases)
        {
            Assert.True(QrCodeCodec.TryEncodeBgra(payload, out var bgra, out var encodeErr, pixelsPerModule: 6, borderModules: 4), encodeErr);
            Assert.True(bgra.Width > 0);
            Assert.Equal(bgra.Width, bgra.Height);
            Assert.Equal(bgra.Width * bgra.Height * 4, bgra.Pixels.Length);

            Assert.True(QrCodeCodec.TryDecodeBgra(bgra.Pixels, bgra.Width, bgra.Height, out var decoded));
            Assert.Equal(payload, decoded);

            var kind = QrCodeCodec.ClassifyPayload(decoded, out var normalized);
            Assert.Equal(expectedKind, kind);
            Assert.Equal(payload, normalized);
        }
    }

    [Fact]
    public void QrCodeCodec_DecodesInvertedLuminanceAndHandlesMalformedOrOversizedInputs()
    {
        // Blank / malformed image buffers fail cleanly without throwing
        var blankBgra = new byte[64 * 64 * 4];
        blankBgra.AsSpan().Fill(255);
        Assert.False(QrCodeCodec.TryDecodeBgra(blankBgra, 64, 64, out _));
        Assert.False(QrCodeCodec.TryDecodeBgra(ReadOnlySpan<byte>.Empty, 0, 0, out _));
        Assert.False(QrCodeCodec.TryDecodeBgra(new byte[10], 64, 64, out _));

        // Empty and oversized payloads fail cleanly
        Assert.False(QrCodeCodec.TryEncodeBgra("", out _, out var emptyErr));
        Assert.False(string.IsNullOrWhiteSpace(emptyErr));
        Assert.False(QrCodeCodec.TryEncodeBgra("   ", out _, out var whitespaceErr));
        Assert.False(string.IsNullOrWhiteSpace(whitespaceErr));

        var oversized = new string('A', QrCodeCodec.MaxPayloadLength + 1);
        Assert.False(QrCodeCodec.TryEncodeBgra(oversized, out _, out var oversizedErr));
        Assert.False(string.IsNullOrWhiteSpace(oversizedErr));

        // Payload classification rejects empty and non-proxy/non-URL text
        Assert.Equal(QrPayloadKind.None, QrCodeCodec.ClassifyPayload("   ", out _));
        Assert.Equal(QrPayloadKind.Invalid, QrCodeCodec.ClassifyPayload("not a proxy link or url", out _));
        Assert.Equal(QrPayloadKind.Invalid, QrCodeCodec.ClassifyPayload("ftp://example.com/file.txt", out _));
    }

    [Fact]
    public void QrCodeCodec_TryDecodeBgra_DecodesInvertedBgraAndComputesBoundedDimensions()
    {
        const string sample = "vless://11111111-2222-3333-4444-555555555555@example.com:443#InvertedBgra";
        Assert.True(QrCodeCodec.TryEncodeBgra(sample, out var bgra, out var encodeErr, pixelsPerModule: 6, borderModules: 4), encodeErr);

        var invertedBgra = new byte[bgra.Pixels.Length];
        for (var p = 0; p < invertedBgra.Length; p += 4)
        {
            invertedBgra[p] = (byte)(255 - bgra.Pixels[p]);
            invertedBgra[p + 1] = (byte)(255 - bgra.Pixels[p + 1]);
            invertedBgra[p + 2] = (byte)(255 - bgra.Pixels[p + 2]);
            invertedBgra[p + 3] = 255;
        }

        Assert.True(QrCodeCodec.TryDecodeBgra(invertedBgra, bgra.Width, bgra.Height, out var decoded));
        Assert.Equal(sample, decoded);

        Assert.True(QrCodeCodec.TryComputeBoundedDimensions(3840, 2160, out var w4k, out var h4k));
        Assert.Equal((2048, 1152), (w4k, h4k));

        Assert.True(QrCodeCodec.TryComputeBoundedDimensions(2160, 3840, out var wPortrait, out var hPortrait));
        Assert.Equal((1152, 2048), (wPortrait, hPortrait));

        Assert.True(QrCodeCodec.TryComputeBoundedDimensions(12000, 8000, out var wLarge, out var hLarge));
        Assert.Equal((2048, 1365), (wLarge, hLarge));

        Assert.True(QrCodeCodec.TryComputeBoundedDimensions(1920, 1080, out var wFhd, out var hFhd));
        Assert.Equal((1920, 1080), (wFhd, hFhd));

        Assert.True(QrCodeCodec.TryComputeBoundedDimensions(1, 10000, out var wThin, out var hThin));
        Assert.Equal((1, 2048), (wThin, hThin));

        Assert.False(QrCodeCodec.TryComputeBoundedDimensions(0, 100, out _, out _));

        Assert.True(QrCodeCodec.IsPixelCountWithinLimit(12000, 8000));
        Assert.True(QrCodeCodec.IsPixelCountWithinLimit(10000, 10000));
        Assert.False(QrCodeCodec.IsPixelCountWithinLimit(10001, 10000));
        Assert.False(QrCodeCodec.IsPixelCountWithinLimit(65535, 65535));
        Assert.False(QrCodeCodec.IsPixelCountWithinLimit((long)int.MaxValue + 1, 1));
        Assert.False(QrCodeCodec.IsPixelCountWithinLimit(0, 100));
    }

    [Fact]
    public void QrCodeCodec_LargeBlankFrameMiss_AvoidsLohReallocation()
    {
        const int width = 2048;
        const int height = 1152;
        var blankBgra = new byte[width * height * 4];
        blankBgra.AsSpan().Fill(255);

        // Warm up ArrayPool<byte>.Shared
        Assert.False(QrCodeCodec.TryDecodeBgra(blankBgra, width, height, out _));

        var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 3; i++)
        {
            Assert.False(QrCodeCodec.TryDecodeBgra(blankBgra, width, height, out _));
        }
        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;

        Assert.True(allocatedBytes < 65_536, $"Expected pooled steady-state allocations < 64 KB, got {allocatedBytes} bytes.");
    }

    [Fact]
    public void CoreConfigBuilder_AllowLanAndBindAddress_DefaultWildcardAndExplicitIp_PinLoopbackController()
    {
        var profile = new HydratedSubscription
        {
            Id = "sub-lan",
            Name = "LanTestSub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK-01", Type = "socks5", Server = "127.0.0.1", Port = 1080 }],
            ClashRules = ["MATCH,PROXY"]
        };

        // 1. Default settings: allow-lan: false, quoted bind-address: '*', loopback external-controller
        var builtDefault = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { MixedPort = 7890, ClashApiPort = 9090 },
            ClashApiSecret = "dart-test-secret-0123456789ab",
            HasGeoData = true
        });
        Assert.Contains("allow-lan: false\n", builtDefault.Yaml);
        Assert.Contains("bind-address: '*'\n", builtDefault.Yaml);
        Assert.Contains("external-controller: '127.0.0.1:9090'", builtDefault.Yaml);
        Assert.True(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(builtDefault.Yaml, out _, out var errDef), errDef);

        // 2. Enabled AllowLan with wildcard '*'
        var builtWildcard = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { MixedPort = 7890, ClashApiPort = 9090, AllowLan = true, BindAddress = "*" },
            ClashApiSecret = "dart-test-secret-0123456789ab",
            HasGeoData = true
        });
        Assert.Contains("allow-lan: true\n", builtWildcard.Yaml);
        Assert.Contains("bind-address: '*'\n", builtWildcard.Yaml);
        Assert.Contains("external-controller: '127.0.0.1:9090'", builtWildcard.Yaml);
        Assert.True(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(builtWildcard.Yaml, out _, out var errWild), errWild);

        // 3. Enabled AllowLan with explicit IPv4 and IPv6 bind addresses
        var builtIpv4 = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { MixedPort = 7890, ClashApiPort = 9090, AllowLan = true, BindAddress = "192.168.1.25" },
            HasGeoData = true
        });
        Assert.Contains("allow-lan: true\n", builtIpv4.Yaml);
        Assert.Contains("bind-address: '192.168.1.25'\n", builtIpv4.Yaml);
        Assert.Contains("external-controller: '127.0.0.1:9090'", builtIpv4.Yaml);

        var builtIpv6 = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { MixedPort = 7890, ClashApiPort = 9090, AllowLan = true, BindAddress = "fd00::1" },
            HasGeoData = true
        });
        Assert.Contains("allow-lan: true\n", builtIpv6.Yaml);
        Assert.Contains("bind-address: 'fd00::1'\n", builtIpv6.Yaml);
        Assert.Contains("external-controller: '127.0.0.1:9090'", builtIpv6.Yaml);
    }

    [Fact]
    public void MainConfig_AllowLanAndQuotedBindAddress_RoundTripSyncAndNoDuplicateKeys()
    {
        var initial = new AppSettings { MixedPort = 7890, ClashApiPort = 9090, AllowLan = true, BindAddress = "*", Language = "en" };
        var tpl = CoreConfigBuilder.BuildMainConfigTemplate(initial);
        Assert.Contains("allow-lan: true\n", tpl);
        Assert.Contains("bind-address: '*'\n", tpl);

        // ValidateAndApplyMainConfigToSettings parses allow-lan & quoted bind-address into AppSettings
        var parsed = new AppSettings { Language = "en" };
        CoreConfigBuilder.ValidateAndApplyMainConfigToSettings(tpl, parsed, isEn: true);
        Assert.True(parsed.AllowLan);
        Assert.Equal("*", parsed.BindAddress);

        // Mutate AppSettings and verify BuildMainConfigEditorText rewrites allow-lan & bind-address in-place
        parsed.AllowLan = false;
        parsed.BindAddress = "192.168.10.42";
        var synced = CoreConfigBuilder.BuildMainConfigEditorText(parsed);
        Assert.Contains("allow-lan: false", synced);
        Assert.Contains("bind-address: '192.168.10.42'", synced);

        var roundTripped = new AppSettings { Language = "en" };
        CoreConfigBuilder.ValidateAndApplyMainConfigToSettings(synced, roundTripped, isEn: true);
        Assert.False(roundTripped.AllowLan);
        Assert.Equal("192.168.10.42", roundTripped.BindAddress);

        // Overlay build must not emit duplicate bind-address keys and must keep external-controller on loopback
        var profile = new HydratedSubscription
        {
            Id = "sub-lan-ov",
            Name = "LanOverlaySub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "JP-01", Type = "socks5", Server = "127.0.0.1", Port = 1080 }],
            ClashRules = ["MATCH,PROXY"]
        };
        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = roundTripped,
            HasGeoData = true
        });
        var firstIdx = built.Yaml.IndexOf("bind-address:", StringComparison.Ordinal);
        Assert.True(firstIdx >= 0);
        Assert.Equal(-1, built.Yaml.IndexOf("bind-address:", firstIdx + 1, StringComparison.Ordinal));
        Assert.Contains("bind-address: '192.168.10.42'\n", built.Yaml);
        Assert.Contains("external-controller: '127.0.0.1:9090'", built.Yaml);

        // Unquoted '*' triggers YAML alias rejection; invalid bind-address string is rejected
        Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ValidateAndApplyMainConfigToSettings("mixed-port: 7890\nbind-address: *\n", new AppSettings(), isEn: true));
        Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ValidateAndApplyMainConfigToSettings("mixed-port: 7890\nbind-address: 'not-an-ip'\n", new AppSettings(), isEn: true));
    }

    [Fact]
    public void BindAddressNormalization_And_LanAddressService_FilteringAndFormatting()
    {
        Assert.True(AppConstants.IsValidBindAddress("*"));
        Assert.True(AppConstants.IsValidBindAddress("192.168.1.10"));
        Assert.True(AppConstants.IsValidBindAddress("0.0.0.0"));
        Assert.True(AppConstants.IsValidBindAddress("::"));
        Assert.True(AppConstants.IsValidBindAddress("fd00::1"));

        Assert.False(AppConstants.IsValidBindAddress(""));
        Assert.False(AppConstants.IsValidBindAddress("   "));
        Assert.False(AppConstants.IsValidBindAddress("not-an-ip"));
        Assert.False(AppConstants.IsValidBindAddress("12345"));
        Assert.False(AppConstants.IsValidBindAddress("fe80::1%12"));

        Assert.Equal("*", AppConstants.NormalizeBindAddress(null));
        Assert.Equal("*", AppConstants.NormalizeBindAddress("  "));
        Assert.Equal("*", AppConstants.NormalizeBindAddress("invalid-host"));
        Assert.Equal("*", AppConstants.NormalizeBindAddress("12345"));
        Assert.Equal("192.168.1.10", AppConstants.NormalizeBindAddress(" 192.168.1.10 "));
        Assert.Equal("fd00::1", AppConstants.NormalizeBindAddress("fd00:0000::1"));

        Assert.Equal("192.168.1.10:7890", LanAddressService.FormatEndpoint("192.168.1.10", 7890));
        Assert.Equal("[fd00::1]:7890", LanAddressService.FormatEndpoint("fd00::1", 7890));

        Assert.True(LanAddressService.IsUsableLanAddress(IPAddress.Parse("192.168.1.10")));
        Assert.True(LanAddressService.IsUsableLanAddress(IPAddress.Parse("10.0.0.5")));
        Assert.True(LanAddressService.IsUsableLanAddress(IPAddress.Parse("fd00::1")));
        Assert.False(LanAddressService.IsUsableLanAddress(IPAddress.Loopback));
        Assert.False(LanAddressService.IsUsableLanAddress(IPAddress.IPv6Loopback));
        Assert.False(LanAddressService.IsUsableLanAddress(IPAddress.Parse("169.254.1.5")));
        Assert.False(LanAddressService.IsUsableLanAddress(IPAddress.Parse("198.18.0.1")));
        Assert.False(LanAddressService.IsUsableLanAddress(IPAddress.Parse("fe80::1")));
        Assert.False(LanAddressService.IsUsableLanAddress(IPAddress.Any));
        Assert.False(LanAddressService.IsUsableLanAddress(IPAddress.IPv6Any));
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
