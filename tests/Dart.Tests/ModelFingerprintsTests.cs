using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dart.Core.Models;
using Dart.Core.Serialization;
using Xunit;
using SC = System.StringComparer;

namespace Dart.Tests;

public sealed class ModelFingerprintsTests
{
    private readonly ITestOutputHelper _output;

    public ModelFingerprintsTests(ITestOutputHelper output)
    {
        _output = output;
    }

    #region Legacy Reference Encoder (JsonSerializer.SerializeToElement + PooledBufferWriter)

    private static string LegacyNodeFingerprint(ProxyNode node) =>
        LegacyHashElement(JsonSerializer.SerializeToElement(node, DartJsonContext.Compact.ProxyNode), "name");

    private static string LegacyConfigFingerprint(HydratedSubscription sub) =>
        LegacyHashElement(JsonSerializer.SerializeToElement(sub.ToPayload(false), DartJsonContext.Compact.SubscriptionPayload), null);

    private static string LegacyConfigPayloadFingerprint(SubscriptionPayload payload)
    {
        SubscriptionPayload norm = new()
        {
            Nodes = payload.Nodes ?? [],
            PolicyGroups = payload.PolicyGroups ?? [],
            ClashRules = payload.ClashRules ?? [],
            ClashRuleProviders = payload.ClashRuleProviders ?? new(SC.Ordinal),
            ClashProxyProviders = payload.ClashProxyProviders ?? new(SC.Ordinal),
            ClashHosts = payload.ClashHosts ?? new(SC.Ordinal),
            ClashDns = payload.ClashDns,
            DnsChecked = false,
            DnsSchemaVersion = 0,
        };
        return LegacyHashElement(JsonSerializer.SerializeToElement(norm, DartJsonContext.Compact.SubscriptionPayload), null);
    }

    private static string LegacyHashElement(JsonElement el, string? skip)
    {
        using var buf = new PooledBufferWriter<byte>(4096);
        LegacyWriteToken(buf, el, skip);
        return Convert.ToHexStringLower(SHA256.HashData(buf.WrittenSpan));
    }

    private static void LegacyWritePrefixed(PooledBufferWriter<byte> buf, byte pre, int val, byte sfx)
    {
        var sp = buf.GetSpan(16);
        sp[0] = pre;
        Utf8Formatter.TryFormat(val, sp[1..], out var w);
        sp[1 + w] = sfx;
        buf.Advance(w + 2);
    }

    private static void LegacyWriteStr(PooledBufferWriter<byte> buf, string s)
    {
        var len = Encoding.UTF8.GetByteCount(s);
        LegacyWritePrefixed(buf, (byte)'s', len, (byte)':');
        if (len > 0)
        {
            Encoding.UTF8.GetBytes(s, buf.GetSpan(len));
            buf.Advance(len);
        }
    }

    private static void LegacyWriteDouble(PooledBufferWriter<byte> buf, double d)
    {
        var dst = buf.GetSpan(48);
        if (!d.TryFormat(dst[1..], out var n, "G17", CultureInfo.InvariantCulture))
        {
            buf.Write("nnull;"u8);
            return;
        }
        dst[0] = (byte)'n';
        dst[1 + n] = (byte)';';
        buf.Advance(n + 2);
    }

    private static void LegacyWriteToken(PooledBufferWriter<byte> buf, JsonElement el, string? skip)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Null or JsonValueKind.Undefined:
                buf.Write("null;"u8);
                break;
            case JsonValueKind.True:
                buf.Write("b1;"u8);
                break;
            case JsonValueKind.False:
                buf.Write("b0;"u8);
                break;
            case JsonValueKind.Number:
                if (el.TryGetDouble(out var d) && double.IsFinite(d)) LegacyWriteDouble(buf, d);
                else buf.Write("nnull;"u8);
                break;
            case JsonValueKind.String:
                LegacyWriteStr(buf, el.GetString() ?? "");
                break;
            case JsonValueKind.Array:
                LegacyWritePrefixed(buf, (byte)'a', el.GetArrayLength(), (byte)'[');
                foreach (var x in el.EnumerateArray()) LegacyWriteToken(buf, x, null);
                buf.Write("]"u8);
                break;
            case JsonValueKind.Object:
                var props = el.EnumerateObject()
                    .Where(p => p.Value.ValueKind != JsonValueKind.Undefined
                        && (skip == null || !string.Equals(p.Name, skip, StringComparison.Ordinal)))
                    .OrderBy(static p => p.Name, SC.Ordinal)
                    .ToList();
                LegacyWritePrefixed(buf, (byte)'o', props.Count, (byte)'{');
                foreach (var p in props)
                {
                    LegacyWriteStr(buf, p.Name);
                    LegacyWriteToken(buf, p.Value, skip != null && p.Name is "rawProxy" or "mihomoProxy" ? skip : null);
                }
                buf.Write("}"u8);
                break;
        }
    }

    #endregion

    private static JsonElement ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static ProxyNode BuildFullyPopulatedNode(string name = "🇭🇰 香港 Node-01") => new()
    {
        Name = name,
        Type = "vless",
        Server = "edge.example.com",
        Port = 443,
        AlterId = 16,
        Tls = true,
        Udp = false,
        SkipCertVerify = true,
        MinIdleSession = 2,
        PortHopInterval = 30,
        ProviderName = "provider-alpha",
        Cipher = "chacha20-ietf-poly1305",
        Password = "p@ssword-密码",
        Uuid = "11111111-2222-3333-4444-555555555555",
        Username = "user-01",
        AuthStr = "auth-secret",
        Flow = "xtls-rprx-vision",
        Network = "ws",
        Plugin = "obfs",
        Obfs = "http",
        Up = "100 Mbps",
        Down = "500 Mbps",
        IdleCheck = "30s",
        PacketEncoding = "xudp",
        Servername = "sni.example.com",
        ClientFingerprint = "chrome",
        ObfsPassword = "obfs-pass",
        CongestionControl = "bbr",
        UdpRelayMode = "native",
        IdleTimeout = "60s",
        DialerProxy = "relay-group",
        Alpn = ["h2", "http/1.1"],
        PluginOpts = new Dictionary<string, JsonElement>(SC.Ordinal)
        {
            ["mode"] = ParseJson("\"websocket\""),
            ["tls"] = ParseJson("true"),
            ["mux"] = ParseJson("false"),
            ["port"] = ParseJson("8443"),
            ["ratio"] = ParseJson("1.25"),
            ["empty"] = ParseJson("null"),
            ["nested"] = ParseJson("{\"z\":1,\"a\":[true,false,null,\"日本語\",-42,3.141592653589793]}")
        },
        Reality = new RealityOptions
        {
            PublicKey = "pub-key-base64",
            ShortId = "0123abcd"
        },
        WsOpts = new WsOptions
        {
            Path = "/ws/v2?token=abc",
            Headers = new Dictionary<string, string>(SC.Ordinal)
            {
                ["Host"] = "cdn.example.com",
                ["X-Custom-Emoji"] = "🚀",
                ["Accept"] = "*/*"
            }
        },
        GrpcOpts = new GrpcOptions
        {
            ServiceName = "grpc-svc-01"
        },
        H2Opts = new H2Options
        {
            Path = "/h2",
            Host = ["h2-a.example.com", "h2-b.example.com"]
        },
        RawProxy = new Dictionary<string, JsonElement>(SC.Ordinal)
        {
            ["name"] = ParseJson($"\"{name}\""),
            ["type"] = ParseJson("\"vless\""),
            ["port"] = ParseJson("443"),
            ["floatVal"] = ParseJson("0.12345678901234568"),
            ["sciVal"] = ParseJson("1e25"),
            ["negZero"] = ParseJson("-0.0"),
            ["flag"] = ParseJson("true"),
            ["off"] = ParseJson("false"),
            ["nothing"] = ParseJson("null"),
            ["rawProxy"] = ParseJson("{\"name\":\"inner-skip\",\"keep\":123}"),
            ["mihomoProxy"] = ParseJson("{\"name\":\"inner-mihomo-skip\",\"keep\":\"yes\"}"),
            ["deepObj"] = ParseJson("{\"k20\":20,\"k19\":19,\"k18\":18,\"k17\":17,\"k16\":16,\"k15\":15,\"k14\":14,\"k13\":13,\"k12\":12,\"k11\":11,\"k10\":10,\"k09\":9,\"k08\":8,\"k07\":7,\"k06\":6,\"k05\":5,\"k04\":4,\"k03\":3,\"k02\":2,\"k01\":1,\"name\":\"not-skipped-here\"}")
        },
        CustomNodeId = "ignored-custom-id"
    };

    private static PolicyGroup BuildFullyPopulatedPolicyGroup() => new()
    {
        Name = "🚀 Proxy",
        Type = "url-test",
        Members = ["🇭🇰 香港 Node-01", "DIRECT"],
        Providers = ["prov-1", "prov-2"],
        Default = "DIRECT",
        Url = "http://www.gstatic.com/generate_204",
        Interval = 300,
        Timeout = 5000,
        Tolerance = 50,
        Lazy = true,
        DisableUdp = false,
        Hidden = true,
        IncludeAll = false,
        IncludeAllProxies = true,
        IncludeAllProviders = false,
        Filter = "HK|JP",
        ExcludeFilter = "Traffic|Expire",
        ExcludeType = "direct",
        ExpectedStatus = "204",
        EmptyFallback = "DIRECT",
        Icon = "https://example.com/icon.svg",
        MaxFailedTimes = 3,
        Strategy = "consistent-hashing"
    };

    private static RuleProviderDef BuildFullyPopulatedRuleProvider() => new()
    {
        Type = "http",
        Behavior = "domain",
        Url = "https://rules.example.com/list.yaml",
        Format = "mrs",
        Interval = 86400,
        Path = "./ruleset/list.mrs",
        Proxy = "DIRECT"
    };

    private static ProfileDnsConfig BuildFullyPopulatedDnsConfig() => new()
    {
        Listen = "127.0.0.1:1053",
        DefaultNameserver = ["223.5.5.5", "119.29.29.29"],
        Nameserver = ["https://1.1.1.1/dns-query", "https://dns.google/dns-query"],
        ProxyServerNameserver = ["https://223.5.5.5/dns-query"],
        DirectNameserver = ["system"],
        Fallback = ["tls://8.8.4.4:853"],
        FakeIpFilter = ["*.lan", "*.local"],
        NameserverPolicy = new Dictionary<string, List<string>>(SC.Ordinal)
        {
            ["+.cn"] = ["223.5.5.5", "119.29.29.29"],
            ["+.corp.internal"] = ["10.0.0.53"]
        },
        ProxyServerNameserverPolicy = new Dictionary<string, List<string>>(SC.Ordinal)
        {
            ["+.edge.example"] = ["1.1.1.1"]
        }
    };

    private static SubscriptionPayload BuildFullyPopulatedPayload() => new()
    {
        Nodes = [BuildFullyPopulatedNode()],
        PolicyGroups = [BuildFullyPopulatedPolicyGroup()],
        ClashRules = ["DOMAIN-SUFFIX,google.com,🚀 Proxy", "MATCH,DIRECT"],
        ClashRuleProviders = new Dictionary<string, RuleProviderDef>(SC.Ordinal)
        {
            ["z-rules"] = BuildFullyPopulatedRuleProvider(),
            ["a-rules"] = new RuleProviderDef { Type = "file", Behavior = "ipcidr", Url = "", Format = "text" }
        },
        ClashProxyProviders = new Dictionary<string, Dictionary<string, JsonElement>>(SC.Ordinal)
        {
            ["provider-b"] = new Dictionary<string, JsonElement>(SC.Ordinal)
            {
                ["type"] = ParseJson("\"http\""),
                ["interval"] = ParseJson("3600"),
                ["health-check"] = ParseJson("{\"enable\":true,\"url\":\"http://cp.cloudflare.com/generate_204\"}")
            },
            ["provider-a"] = new Dictionary<string, JsonElement>(SC.Ordinal)
            {
                ["type"] = ParseJson("\"file\""),
                ["path"] = ParseJson("\"./providers/a.yaml\"")
            }
        },
        ClashHosts = new Dictionary<string, List<string>>(SC.Ordinal)
        {
            ["b.local"] = ["127.0.0.2"],
            ["a.local"] = ["127.0.0.1", "::1"]
        },
        ClashDns = BuildFullyPopulatedDnsConfig(),
        DnsChecked = true,
        DnsSchemaVersion = SubscriptionPayload.CurrentDnsSchemaVersion
    };

    private static HydratedSubscription ToHydrated(SubscriptionPayload p) => new()
    {
        Id = "sub-1",
        Name = "Test Profile",
        Url = "https://sub.example.com/profile",
        Format = "clash",
        Nodes = p.Nodes,
        PolicyGroups = p.PolicyGroups,
        ClashRules = p.ClashRules,
        ClashRuleProviders = p.ClashRuleProviders,
        ClashProxyProviders = p.ClashProxyProviders,
        ClashHosts = p.ClashHosts,
        ClashDns = p.ClashDns,
        Raw = "proxies: []"
    };

    [Fact]
    public void Differential_FullyPopulatedProfile_MatchesLegacyExactly()
    {
        var payload = BuildFullyPopulatedPayload();
        var sub = ToHydrated(payload);

        Assert.Equal(LegacyConfigPayloadFingerprint(payload), ModelFingerprints.ConfigPayloadFingerprint(payload));
        Assert.Equal(LegacyConfigFingerprint(sub), ModelFingerprints.ConfigFingerprint(sub));
        Assert.Equal(LegacyNodeFingerprint(payload.Nodes[0]), ModelFingerprints.NodeFingerprint(payload.Nodes[0]));
    }

    [Fact]
    public void Differential_SparseAndEmptyProfiles_MatchesLegacyExactly()
    {
        var emptyPayload = new SubscriptionPayload();
        var emptySub = new HydratedSubscription();
        var minimalNode = new ProxyNode { Name = "min", Type = "ss", Server = "1.2.3.4", Port = 8388 };

        Assert.Equal(LegacyConfigPayloadFingerprint(emptyPayload), ModelFingerprints.ConfigPayloadFingerprint(emptyPayload));
        Assert.Equal(LegacyConfigFingerprint(emptySub), ModelFingerprints.ConfigFingerprint(emptySub));
        Assert.Equal(LegacyNodeFingerprint(minimalNode), ModelFingerprints.NodeFingerprint(minimalNode));
        Assert.Equal(LegacyNodeFingerprint(null!), ModelFingerprints.NodeFingerprint(null!));
    }

    [Fact]
    public void Differential_NullCollectionsAndNullElements_MatchesLegacyExactly()
    {
        var nullPayload = new SubscriptionPayload
        {
            Nodes = null!,
            PolicyGroups = null!,
            ClashRules = null!,
            ClashRuleProviders = null!,
            ClashProxyProviders = null!,
            ClashHosts = null!,
            ClashDns = null
        };
        var nullSub = new HydratedSubscription
        {
            Nodes = null!,
            PolicyGroups = null!,
            ClashRules = null!,
            ClashRuleProviders = null!,
            ClashProxyProviders = null!,
            ClashHosts = null!,
            ClashDns = null
        };

        Assert.Equal(LegacyConfigPayloadFingerprint(nullPayload), ModelFingerprints.ConfigPayloadFingerprint(nullPayload));
        Assert.Equal(LegacyConfigFingerprint(nullSub), ModelFingerprints.ConfigFingerprint(nullSub));

        var trickyPayload = new SubscriptionPayload
        {
            Nodes =
            [
                null!,
                new ProxyNode
                {
                    Name = null!,
                    Type = null!,
                    Server = null!,
                    Port = 0,
                    Alpn = ["h2", null!],
                    WsOpts = new WsOptions
                    {
                        Path = null!,
                        Headers = new Dictionary<string, string>(SC.Ordinal)
                        {
                            ["k1"] = null!,
                            ["k2"] = "v2"
                        }
                    },
                    GrpcOpts = new GrpcOptions { ServiceName = null! },
                    H2Opts = new H2Options { Path = null!, Host = null },
                    Reality = new RealityOptions { PublicKey = null, ShortId = null },
                    RawProxy = new Dictionary<string, JsonElement>(SC.Ordinal)
                    {
                        ["name"] = ParseJson("\"only-key-skipped\"")
                    }
                }
            ],
            PolicyGroups =
            [
                null!,
                new PolicyGroup { Name = null!, Type = null!, Members = null! }
            ],
            ClashRules = ["MATCH,DIRECT", null!],
            ClashRuleProviders = new Dictionary<string, RuleProviderDef>(SC.Ordinal)
            {
                ["null-def"] = null!,
                ["only-def"] = new RuleProviderDef { Type = null!, Behavior = null!, Url = null!, Format = null! }
            },
            ClashProxyProviders = new Dictionary<string, Dictionary<string, JsonElement>>(SC.Ordinal)
            {
                ["null-pp"] = null!,
                ["empty-pp"] = new Dictionary<string, JsonElement>(SC.Ordinal)
            },
            ClashHosts = new Dictionary<string, List<string>>(SC.Ordinal)
            {
                ["null-host"] = null!,
                ["single-host"] = ["1.1.1.1", null!]
            },
            ClashDns = new ProfileDnsConfig
            {
                DefaultNameserver = null!,
                Nameserver = null!,
                ProxyServerNameserver = null!,
                DirectNameserver = null!,
                Fallback = null!,
                FakeIpFilter = null!,
                NameserverPolicy = null!,
                ProxyServerNameserverPolicy = null!
            }
        };

        Assert.Equal(LegacyConfigPayloadFingerprint(trickyPayload), ModelFingerprints.ConfigPayloadFingerprint(trickyPayload));
        Assert.Equal(LegacyNodeFingerprint(trickyPayload.Nodes[1]), ModelFingerprints.NodeFingerprint(trickyPayload.Nodes[1]));
    }

    [Fact]
    public void Differential_NonAsciiAndLargeStringsCrossingChunkBoundary_MatchesLegacyExactly()
    {
        var largeAscii = new string('A', 20_000);
        var largeUtf8 = string.Concat(Enumerable.Repeat("🇭🇰香港日本語한국어🚀", 1_500));

        var node = new ProxyNode
        {
            Name = "测试节点-" + largeUtf8[..64],
            Type = "vmess",
            Server = "unicode.example.com",
            Port = 443,
            Password = largeAscii,
            Servername = largeUtf8,
            WsOpts = new WsOptions
            {
                Path = "/" + largeUtf8[..200],
                Headers = new Dictionary<string, string>(SC.Ordinal)
                {
                    ["X-Large"] = largeUtf8
                }
            }
        };
        var payload = new SubscriptionPayload
        {
            Nodes = [node],
            ClashRules = [largeAscii, largeUtf8]
        };

        Assert.Equal(LegacyNodeFingerprint(node), ModelFingerprints.NodeFingerprint(node));
        Assert.Equal(LegacyConfigPayloadFingerprint(payload), ModelFingerprints.ConfigPayloadFingerprint(payload));
        Assert.Equal(LegacyConfigFingerprint(ToHydrated(payload)), ModelFingerprints.ConfigFingerprint(ToHydrated(payload)));
    }

    [Fact]
    public void NodeRename_InvarianceAndSensitivity_AndSpecialRules()
    {
        var nodeA = BuildFullyPopulatedNode("🇭🇰 Node A");
        var nodeB = BuildFullyPopulatedNode("🇭🇰 Node B");
        nodeB.CustomNodeId = "different-ignored-custom-id";

        // NodeFingerprint ignores top-level Name, RawProxy["name"], and [JsonIgnore] CustomNodeId
        var fpA = ModelFingerprints.NodeFingerprint(nodeA);
        var fpB = ModelFingerprints.NodeFingerprint(nodeB);
        Assert.Equal(fpA, fpB);
        Assert.Equal(LegacyNodeFingerprint(nodeA), fpA);
        Assert.Equal(LegacyNodeFingerprint(nodeB), fpB);

        // ConfigFingerprint DOES reflect node rename
        var subA = ToHydrated(new SubscriptionPayload { Nodes = [nodeA] });
        var subB = ToHydrated(new SubscriptionPayload { Nodes = [nodeB] });
        Assert.NotEqual(ModelFingerprints.ConfigFingerprint(subA), ModelFingerprints.ConfigFingerprint(subB));
        Assert.Equal(LegacyConfigFingerprint(subA), ModelFingerprints.ConfigFingerprint(subA));
        Assert.Equal(LegacyConfigFingerprint(subB), ModelFingerprints.ConfigFingerprint(subB));

        // DnsChecked & DnsSchemaVersion are normalized to default in ConfigPayloadFingerprint
        var p1 = BuildFullyPopulatedPayload();
        p1.DnsChecked = false;
        p1.DnsSchemaVersion = 0;
        var p2 = BuildFullyPopulatedPayload();
        p2.DnsChecked = true;
        p2.DnsSchemaVersion = 99;
        Assert.Equal(ModelFingerprints.ConfigPayloadFingerprint(p1), ModelFingerprints.ConfigPayloadFingerprint(p2));
        Assert.Equal(LegacyConfigPayloadFingerprint(p2), ModelFingerprints.ConfigPayloadFingerprint(p2));
    }

    [Fact]
    public void ConcurrentCallers_ProduceIdenticalDeterministicHashes()
    {
        var payload = BuildFullyPopulatedPayload();
        var sub = ToHydrated(payload);
        var node = payload.Nodes[0];

        var expectedConfig = LegacyConfigFingerprint(sub);
        var expectedPayload = LegacyConfigPayloadFingerprint(payload);
        var expectedNode = LegacyNodeFingerprint(node);

        Parallel.For(0, 64, _ =>
        {
            Assert.Equal(expectedConfig, ModelFingerprints.ConfigFingerprint(sub));
            Assert.Equal(expectedPayload, ModelFingerprints.ConfigPayloadFingerprint(payload));
            Assert.Equal(expectedNode, ModelFingerprints.NodeFingerprint(node));
        });
    }

    [Fact]
    public void SchemaDriftGuard_AllSerializedModelPropertiesAreCoveredAndMatchLegacy()
    {
        static string[] GetSerializedProperties(Type type) => type
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(static p => p.CanRead && p.GetIndexParameters().Length == 0)
            .Where(static p =>
            {
                var ji = p.GetCustomAttribute<JsonIgnoreAttribute>();
                return ji is null || ji.Condition != JsonIgnoreCondition.Always;
            })
            .Where(static p => !(p.DeclaringType == typeof(ProxyNode) && p.Name == nameof(ProxyNode.LegacyMihomoProxy)))
            .Select(static p => p.Name)
            .OrderBy(static n => n, SC.Ordinal)
            .ToArray();

        // 1. Guard exact property sets for all 9 model types so adding/renaming a property fails CI immediately.
        Assert.Equal(
            [
                nameof(SubscriptionPayload.ClashDns),
                nameof(SubscriptionPayload.ClashHosts),
                nameof(SubscriptionPayload.ClashProxyProviders),
                nameof(SubscriptionPayload.ClashRuleProviders),
                nameof(SubscriptionPayload.ClashRules),
                nameof(SubscriptionPayload.DnsChecked),
                nameof(SubscriptionPayload.DnsSchemaVersion),
                nameof(SubscriptionPayload.Nodes),
                nameof(SubscriptionPayload.PolicyGroups)
            ],
            GetSerializedProperties(typeof(SubscriptionPayload)));

        Assert.Equal(
            [
                nameof(ProxyNode.Alpn),
                nameof(ProxyNode.AlterId),
                nameof(ProxyNode.AuthStr),
                nameof(ProxyNode.Cipher),
                nameof(ProxyNode.ClientFingerprint),
                nameof(ProxyNode.CongestionControl),
                nameof(ProxyNode.DialerProxy),
                nameof(ProxyNode.Down),
                nameof(ProxyNode.Flow),
                nameof(ProxyNode.GrpcOpts),
                nameof(ProxyNode.H2Opts),
                nameof(ProxyNode.IdleCheck),
                nameof(ProxyNode.IdleTimeout),
                nameof(ProxyNode.MinIdleSession),
                nameof(ProxyNode.Name),
                nameof(ProxyNode.Network),
                nameof(ProxyNode.Obfs),
                nameof(ProxyNode.ObfsPassword),
                nameof(ProxyNode.PacketEncoding),
                nameof(ProxyNode.Password),
                nameof(ProxyNode.Plugin),
                nameof(ProxyNode.PluginOpts),
                nameof(ProxyNode.Port),
                nameof(ProxyNode.PortHopInterval),
                nameof(ProxyNode.ProviderName),
                nameof(ProxyNode.RawProxy),
                nameof(ProxyNode.Reality),
                nameof(ProxyNode.Server),
                nameof(ProxyNode.Servername),
                nameof(ProxyNode.SkipCertVerify),
                nameof(ProxyNode.Tls),
                nameof(ProxyNode.Type),
                nameof(ProxyNode.Udp),
                nameof(ProxyNode.UdpRelayMode),
                nameof(ProxyNode.Up),
                nameof(ProxyNode.Username),
                nameof(ProxyNode.Uuid),
                nameof(ProxyNode.WsOpts)
            ],
            GetSerializedProperties(typeof(ProxyNode)));

        Assert.Equal(
            [
                nameof(PolicyGroup.Default),
                nameof(PolicyGroup.DisableUdp),
                nameof(PolicyGroup.EmptyFallback),
                nameof(PolicyGroup.ExcludeFilter),
                nameof(PolicyGroup.ExcludeType),
                nameof(PolicyGroup.ExpectedStatus),
                nameof(PolicyGroup.Filter),
                nameof(PolicyGroup.Hidden),
                nameof(PolicyGroup.Icon),
                nameof(PolicyGroup.IncludeAll),
                nameof(PolicyGroup.IncludeAllProviders),
                nameof(PolicyGroup.IncludeAllProxies),
                nameof(PolicyGroup.Interval),
                nameof(PolicyGroup.Lazy),
                nameof(PolicyGroup.MaxFailedTimes),
                nameof(PolicyGroup.Members),
                nameof(PolicyGroup.Name),
                nameof(PolicyGroup.Providers),
                nameof(PolicyGroup.Strategy),
                nameof(PolicyGroup.Timeout),
                nameof(PolicyGroup.Tolerance),
                nameof(PolicyGroup.Type),
                nameof(PolicyGroup.Url)
            ],
            GetSerializedProperties(typeof(PolicyGroup)));

        Assert.Equal(
            [
                nameof(RuleProviderDef.Behavior),
                nameof(RuleProviderDef.Format),
                nameof(RuleProviderDef.Interval),
                nameof(RuleProviderDef.Path),
                nameof(RuleProviderDef.Proxy),
                nameof(RuleProviderDef.Type),
                nameof(RuleProviderDef.Url)
            ],
            GetSerializedProperties(typeof(RuleProviderDef)));

        Assert.Equal(
            [
                nameof(ProfileDnsConfig.DefaultNameserver),
                nameof(ProfileDnsConfig.DirectNameserver),
                nameof(ProfileDnsConfig.FakeIpFilter),
                nameof(ProfileDnsConfig.Fallback),
                nameof(ProfileDnsConfig.Listen),
                nameof(ProfileDnsConfig.Nameserver),
                nameof(ProfileDnsConfig.NameserverPolicy),
                nameof(ProfileDnsConfig.ProxyServerNameserver),
                nameof(ProfileDnsConfig.ProxyServerNameserverPolicy)
            ],
            GetSerializedProperties(typeof(ProfileDnsConfig)));

        Assert.Equal(
            [nameof(RealityOptions.PublicKey), nameof(RealityOptions.ShortId)],
            GetSerializedProperties(typeof(RealityOptions)));

        Assert.Equal(
            [nameof(WsOptions.Headers), nameof(WsOptions.Path)],
            GetSerializedProperties(typeof(WsOptions)));

        Assert.Equal(
            [nameof(GrpcOptions.ServiceName)],
            GetSerializedProperties(typeof(GrpcOptions)));

        Assert.Equal(
            [nameof(H2Options.Host), nameof(H2Options.Path)],
            GetSerializedProperties(typeof(H2Options)));

        // 2. Verify every serialized property is populated on our full fixture and matches legacy output bit-for-bit.
        var payload = BuildFullyPopulatedPayload();
        var node = payload.Nodes[0];
        var group = payload.PolicyGroups[0];
        var ruleProv = payload.ClashRuleProviders["z-rules"];
        var dns = payload.ClashDns!;

        static void AssertAllSerializedPropertiesNonNull(object instance)
        {
            foreach (var propName in GetSerializedProperties(instance.GetType()))
            {
                var value = instance.GetType().GetProperty(propName)!.GetValue(instance);
                Assert.NotNull(value);
            }
        }

        AssertAllSerializedPropertiesNonNull(payload);
        AssertAllSerializedPropertiesNonNull(node);
        AssertAllSerializedPropertiesNonNull(node.Reality!);
        AssertAllSerializedPropertiesNonNull(node.WsOpts!);
        AssertAllSerializedPropertiesNonNull(node.GrpcOpts!);
        AssertAllSerializedPropertiesNonNull(node.H2Opts!);
        AssertAllSerializedPropertiesNonNull(group);
        AssertAllSerializedPropertiesNonNull(ruleProv);
        AssertAllSerializedPropertiesNonNull(dns);

        Assert.Equal(LegacyConfigPayloadFingerprint(payload), ModelFingerprints.ConfigPayloadFingerprint(payload));
        Assert.Equal(LegacyNodeFingerprint(node), ModelFingerprints.NodeFingerprint(node));
    }

    [Fact]
    public void Benchmark_LargeProfile_StreamingVsLegacy_RecordsLatencyAndAllocations()
    {
        var nodes = new List<ProxyNode>(1_000);
        for (var i = 0; i < 1_000; i++)
        {
            nodes.Add(new ProxyNode
            {
                Name = $"🇭🇰 香港 Node-{i:D4}",
                Type = i % 2 == 0 ? "vless" : "vmess",
                Server = $"edge-{i}.example.com",
                Port = 443,
                Tls = true,
                Udp = true,
                Uuid = "11111111-2222-3333-4444-555555555555",
                Servername = "sni.example.com",
                Flow = i % 2 == 0 ? "xtls-rprx-vision" : null,
                Network = "ws",
                Reality = i % 2 == 0 ? new RealityOptions { PublicKey = "pubkey-1234567890", ShortId = "0123" } : null,
                WsOpts = new WsOptions
                {
                    Path = $"/ws/{i}",
                    Headers = new Dictionary<string, string>(SC.Ordinal)
                    {
                        ["Host"] = "cdn.example.com",
                        ["X-Node"] = i.ToString(CultureInfo.InvariantCulture)
                    }
                },
                RawProxy = new Dictionary<string, JsonElement>(SC.Ordinal)
                {
                    ["name"] = ParseJson($"\"🇭🇰 香港 Node-{i:D4}\""),
                    ["type"] = ParseJson(i % 2 == 0 ? "\"vless\"" : "\"vmess\""),
                    ["server"] = ParseJson($"\"edge-{i}.example.com\""),
                    ["port"] = ParseJson("443"),
                    ["tls"] = ParseJson("true"),
                    ["udp"] = ParseJson("true")
                }
            });
        }

        var groups = new List<PolicyGroup>(20);
        for (var i = 0; i < 20; i++)
        {
            groups.Add(new PolicyGroup
            {
                Name = $"Group-{i:D2}",
                Type = "url-test",
                Members = nodes.Skip(i * 50).Take(50).Select(static n => n.Name).ToList(),
                Url = "http://www.gstatic.com/generate_204",
                Interval = 300,
                Tolerance = 50
            });
        }

        var rules = new List<string>(10_000);
        for (var i = 0; i < 10_000; i++)
        {
            rules.Add($"DOMAIN-SUFFIX,svc{i}.example.net,Group-{i % 20:D2}");
        }

        var sub = new HydratedSubscription
        {
            Id = "bench-large",
            Name = "Large Benchmark Profile",
            Nodes = nodes,
            PolicyGroups = groups,
            ClashRules = rules,
            ClashRuleProviders = new Dictionary<string, RuleProviderDef>(SC.Ordinal)
            {
                ["rp-1"] = BuildFullyPopulatedRuleProvider(),
                ["rp-2"] = BuildFullyPopulatedRuleProvider()
            },
            ClashProxyProviders = new Dictionary<string, Dictionary<string, JsonElement>>(SC.Ordinal)
            {
                ["pp-1"] = new Dictionary<string, JsonElement>(SC.Ordinal)
                {
                    ["type"] = ParseJson("\"http\""),
                    ["url"] = ParseJson("\"https://provider.example.com/nodes.yaml\""),
                    ["interval"] = ParseJson("3600")
                }
            },
            ClashHosts = new Dictionary<string, List<string>>(SC.Ordinal)
            {
                ["host-a.local"] = ["127.0.0.1"],
                ["host-b.local"] = ["127.0.0.2"]
            },
            ClashDns = BuildFullyPopulatedDnsConfig()
        };

        static (double MedianMs, long AllocBytes, string LastHash) Measure(Func<string> action, int warmup, int runs)
        {
            var last = "";
            for (var i = 0; i < warmup; i++) last = action();
            var times = new double[runs];
            long totalAlloc = 0;
            for (var i = 0; i < runs; i++)
            {
                var beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
                var t0 = Stopwatch.GetTimestamp();
                last = action();
                times[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                totalAlloc += GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;
            }
            Array.Sort(times);
            return (Math.Round(times[runs / 2], 3), totalAlloc / runs, last);
        }

        var legacyConfig = Measure(() => LegacyConfigFingerprint(sub), warmup: 2, runs: 7);
        var streamConfig = Measure(() => ModelFingerprints.ConfigFingerprint(sub), warmup: 2, runs: 7);

        var legacyNodes = Measure(() =>
        {
            var h = "";
            for (var i = 0; i < nodes.Count; i++) h = LegacyNodeFingerprint(nodes[i]);
            return h;
        }, warmup: 2, runs: 7);

        var streamNodes = Measure(() =>
        {
            var h = "";
            for (var i = 0; i < nodes.Count; i++) h = ModelFingerprints.NodeFingerprint(nodes[i]);
            return h;
        }, warmup: 2, runs: 7);

        _output.WriteLine($"ConfigFingerprint (1000 nodes, 10000 rules):");
        _output.WriteLine($"  Legacy:    {legacyConfig.MedianMs:F3} ms, {legacyConfig.AllocBytes:N0} bytes/call");
        _output.WriteLine($"  Streaming: {streamConfig.MedianMs:F3} ms, {streamConfig.AllocBytes:N0} bytes/call");
        _output.WriteLine($"  Speedup:   {(legacyConfig.MedianMs / Math.Max(streamConfig.MedianMs, 0.001)):F2}x, Alloc reduction: {(1.0 - (double)streamConfig.AllocBytes / Math.Max(legacyConfig.AllocBytes, 1)) * 100:F1}%");

        _output.WriteLine($"NodeFingerprint x 1000 nodes:");
        _output.WriteLine($"  Legacy:    {legacyNodes.MedianMs:F3} ms, {legacyNodes.AllocBytes:N0} bytes/batch");
        _output.WriteLine($"  Streaming: {streamNodes.MedianMs:F3} ms, {streamNodes.AllocBytes:N0} bytes/batch");
        _output.WriteLine($"  Speedup:   {(legacyNodes.MedianMs / Math.Max(streamNodes.MedianMs, 0.001)):F2}x, Alloc reduction: {(1.0 - (double)streamNodes.AllocBytes / Math.Max(legacyNodes.AllocBytes, 1)) * 100:F1}%");

        Assert.Equal(legacyConfig.LastHash, streamConfig.LastHash);
        Assert.Equal(legacyNodes.LastHash, streamNodes.LastHash);
        Assert.True(streamConfig.AllocBytes < legacyConfig.AllocBytes / 10,
            $"Expected streaming ConfigFingerprint allocations ({streamConfig.AllocBytes:N0} B) to be <10% of legacy ({legacyConfig.AllocBytes:N0} B).");
        Assert.True(streamNodes.AllocBytes < legacyNodes.AllocBytes / 5,
            $"Expected streaming NodeFingerprint allocations ({streamNodes.AllocBytes:N0} B) to be <20% of legacy ({legacyNodes.AllocBytes:N0} B).");
    }
}
