using System.Diagnostics;
using Dart.Core.Converter;
using Dart.Core.Models;
using Xunit;

namespace Dart.Tests;

[Collection("SerialHeavyProcessAndBenchmarks")]
public sealed class DnsIndexingAndCacheTests
{
    private static HydratedSubscription CreateRichDnsProfile(string id = "dns-parity")
    {
        return new HydratedSubscription
        {
            Id = id,
            Name = "DNS Parity Profile",
            Format = "clash",
            Nodes =
            [
                new ProxyNode { Name = "Node-Exact", Type = "trojan", Server = "exact.node.example", Port = 443, Password = "pw" },
                new ProxyNode { Name = "Node-Plus", Type = "trojan", Server = "plus.example", Port = 443, Password = "pw" },
                new ProxyNode { Name = "Node-Star", Type = "trojan", Server = "a.b.star.example", Port = 443, Password = "pw" },
                new ProxyNode { Name = "Node-Dot", Type = "trojan", Server = "sub.dot.example", Port = 443, Password = "pw" },
                new ProxyNode { Name = "Node-Mid", Type = "trojan", Server = "api-v2.cdn.example", Port = 443, Password = "pw" },
                new ProxyNode { Name = "Node-Alias", Type = "trojan", Server = "alias.entry.example", Port = 443, Password = "pw" },
                new ProxyNode { Name = "Node-StaticIp", Type = "trojan", Server = "static-node.example", Port = 443, Password = "pw" },
                new ProxyNode { Name = "Node-Unmatched", Type = "trojan", Server = "unmatched.other.example", Port = 443, Password = "pw" }
            ],
            ClashDns = new ProfileDnsConfig
            {
                DefaultNameserver = ["223.5.5.5", "119.29.29.29"],
                ProxyServerNameserver = ["https://priv-proxy.internal/dns-query"],
                Nameserver = ["https://priv-main.internal/dns-query", "https://223.5.5.5/dns-query"],
                ProxyServerNameserverPolicy = new Dictionary<string, List<string>>(StringComparer.Ordinal)
                {
                    ["+.ps-override.example"] = ["https://ps-dns.internal/dns-query"]
                },
                NameserverPolicy = new Dictionary<string, List<string>>(StringComparer.Ordinal)
                {
                    ["exact.node.example"] = ["https://exact-dns.internal/dns-query"],
                    ["+.plus.example"] = ["https://plus-dns.internal/dns-query"],
                    ["*.star.example"] = ["https://star-dns.internal/dns-query"],
                    [".dot.example"] = ["https://dot-dns.internal/dns-query"],
                    ["api-*.cdn.example"] = ["https://mid-dns.internal/dns-query"],
                    ["+.ps-override.example"] = ["https://ns-lower.internal/dns-query"],
                    ["+.tie.example"] = ["https://tie-first.internal/dns-query"],
                    ["*.tie.example"] = ["https://tie-second.internal/dns-query"],
                    ["+.specific.tie.example"] = ["https://tie-longer.internal/dns-query"],
                    ["deep.specific.tie.example"] = ["https://tie-exact.internal/dns-query"],
                    ["+.selfloop.internal"] = ["https://dns.selfloop.internal/dns-query"],
                    ["+.nonloop.internal"] = ["https://dns.nonloop.internal/dns-query", "https://external-boot.internal/dns-query"],
                    ["+.cname-target.example"] = ["https://cname-dns.internal/dns-query"]
                }
            },
            ClashHosts = new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                ["alias.entry.example"] = ["hop1.entry.example"],
                ["app-alias.entry.example"] = ["hop1.entry.example"],
                ["*.hop1.entry.example"] = ["wrong-sub.example"],
                ["+.hop1.entry.example"] = ["final.cname-target.example"],
                ["static-node.example"] = ["10.0.0.5"],
                ["*.ip-wild.example"] = ["10.1.0.1"],
                ["a.ip-wild.example"] = ["10.1.0.2"],
                ["exact-first.ip.example"] = ["10.2.0.1"],
                ["+.exact-first.ip.example"] = ["10.2.0.2"],
                ["api-*.ip-mid.example"] = ["10.3.0.1"],
                ["priv-static.internal"] = ["10.9.9.9"]
            }
        };
    }

    [Fact]
    public void DnsPatternIndexing_PreservesExactSuffixWildcardTieBreakHostsAndBootstrapParity()
    {
        var profile = CreateRichDnsProfile();
        var settings = new AppSettings
        {
            EnableTun = true,
            UseProfileDns = true,
            EnableDnsOverride = false,
            ClashMode = "rule"
        };

        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = settings,
            HasGeoData = true
        });

        // 1. Exact, +., *., leading ., and mid-string * matching semantics
        Assert.Equal("https://exact-dns.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "exact.node.example", "DIRECT").Resolver);
        Assert.Equal("https://plus-dns.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "plus.example", "DIRECT").Resolver);
        Assert.Equal("https://plus-dns.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "sub.plus.example", "DIRECT").Resolver);

        // *.star.example matches subdomains (including multi-label) but NOT apex star.example
        Assert.Equal("https://star-dns.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "a.b.star.example", "DIRECT").Resolver);
        Assert.NotEqual("https://star-dns.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "star.example", "DIRECT").Resolver);

        // .dot.example matches subdomains but NOT apex dot.example
        Assert.Equal("https://dot-dns.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "sub.dot.example", "DIRECT").Resolver);
        Assert.NotEqual("https://dot-dns.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "dot.example", "DIRECT").Resolver);

        // Mid-string * matches single label without crossing dots
        Assert.Equal("https://mid-dns.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "api-v2.cdn.example", "DIRECT").Resolver);
        Assert.NotEqual("https://mid-dns.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "api-v2.extra.cdn.example", "DIRECT").Resolver);

        // 2. Specificity and first-entry tie-breaking
        // Equal specificity (+ vs * on same suffix): earlier entry (+.) wins
        Assert.Equal("https://tie-first.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "foo.tie.example", "DIRECT").Resolver);
        // Longer suffix beats shorter suffix
        Assert.Equal("https://tie-longer.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "x.specific.tie.example", "DIRECT").Resolver);
        // Exact beats suffix
        Assert.Equal("https://tie-exact.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "deep.specific.tie.example", "DIRECT").Resolver);

        // 3. Duplicate policy overwrite behavior:
        // ProxyServerNameserverPolicy wins in psPol (overwrite=false on NameserverPolicy), while NameserverPolicy overwrites tmPol
        Assert.Equal("https://ps-dns.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "svc.ps-override.example", "DIRECT").Resolver);

        // 4. Host CNAME chains and first-match IP precedence
        // Non-node alias app-alias.entry.example -> hop1.entry.example -> final.cname-target.example -> +.cname-target.example
        Assert.Equal("https://cname-dns.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "app-alias.entry.example", "DIRECT").Resolver);
        // Node alias alias.entry.example is itself pinned as an exact node domain in psPol using priv-proxy.internal
        Assert.Equal("https://priv-proxy.internal/dns-query#DIRECT",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "alias.entry.example", "DIRECT").Resolver);
        // First-match IP precedence: *.ip-wild.example was declared BEFORE a.ip-wild.example
        Assert.Equal("hosts (10.1.0.1)",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "a.ip-wild.example", "DIRECT").Resolver);
        // exact-first.ip.example was declared BEFORE +.exact-first.ip.example
        Assert.Equal("hosts (10.2.0.1)",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "exact-first.ip.example", "DIRECT").Resolver);
        // Mid-string * IP host rule (must not cross dots)
        Assert.Equal("hosts (10.3.0.1)",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "api-99.ip-mid.example", "DIRECT").Resolver);
        Assert.NotEqual("hosts (10.3.0.1)",
            CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "api-99.sub.ip-mid.example", "DIRECT").Resolver);

        // 5. Private resolver bootstrap loop-prevention pinning in generated YAML
        // dns.selfloop.internal is only matched by +.selfloop.internal pointing to itself -> pinned to bootstrap
        Assert.Contains("dns.selfloop.internal:", built.Yaml, StringComparison.Ordinal);
        // unmatched.other.example gets chunked into proxy-server-nameserver-policy using priv-proxy.internal
        Assert.Contains("unmatched.other.example", built.Yaml, StringComparison.Ordinal);
        // priv-proxy.internal is pinned to bootstrap because it has no non-self policy
        Assert.Contains("priv-proxy.internal:", built.Yaml, StringComparison.Ordinal);
        // dns.nonloop.internal has external-boot.internal in its policy -> NOT all-self
        Assert.DoesNotContain("    dns.nonloop.internal:\n      - '223.5.5.5#DIRECT'", built.Yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void DescribeEffectiveDnsForHost_CachesSnapshotAndInvalidatesOnEveryRelevantInputChange()
    {
        var profileA = CreateRichDnsProfile("cache-a");
        var profileB = CreateRichDnsProfile("cache-b");
        profileB.ClashDns!.NameserverPolicy!["+.plus.example"] = ["https://profile-b-dns.internal/dns-query"];

        var settings = new AppSettings
        {
            EnableTun = true,
            UseProfileDns = true,
            EnableDnsOverride = false,
            UseBuiltinRules = false,
            ClashMode = "rule",
            DnsLocal = "223.5.5.5",
            DnsRemote = "https://1.1.1.1/dns-query",
            MainConfigYaml = null
        };

        // First call populates cache
        var r1 = CoreConfigBuilder.DescribeEffectiveDnsForHost(profileA, settings, "sub.plus.example", "DIRECT");
        Assert.Equal("https://plus-dns.internal/dns-query#DIRECT", r1.Resolver);
        var buildsAfterFirst = CoreConfigBuilder.EffectiveDnsCacheBuildCount;

        // Repeated calls with different hosts and finalOutbound values must reuse snapshot (0 rebuilds)
        var r2 = CoreConfigBuilder.DescribeEffectiveDnsForHost(profileA, settings, "exact.node.example", "DIRECT");
        var r3 = CoreConfigBuilder.DescribeEffectiveDnsForHost(profileA, settings, "a.b.star.example", "PROXY");
        var r4 = CoreConfigBuilder.DescribeEffectiveDnsForHost(profileA, settings, "app-alias.entry.example", "DIRECT");
        Assert.Equal("https://exact-dns.internal/dns-query#DIRECT", r2.Resolver);
        Assert.Equal("https://star-dns.internal/dns-query#DIRECT", r3.Resolver);
        Assert.Equal("https://cname-dns.internal/dns-query#DIRECT", r4.Resolver);
        Assert.Equal(buildsAfterFirst, CoreConfigBuilder.EffectiveDnsCacheBuildCount);

        // 1. Changing UseProfileDns invalidates cache
        var sNoProfDns = settings.Clone();
        sNoProfDns.UseProfileDns = false;
        var rNoProf = CoreConfigBuilder.DescribeEffectiveDnsForHost(profileA, sNoProfDns, "sub.plus.example", "DIRECT");
        Assert.Equal("223.5.5.5", rNoProf.Resolver);
        Assert.True(CoreConfigBuilder.EffectiveDnsCacheBuildCount > buildsAfterFirst);
        var builds = CoreConfigBuilder.EffectiveDnsCacheBuildCount;

        // 2. Changing EnableDnsOverride invalidates cache
        var sOverride = settings.Clone();
        sOverride.EnableDnsOverride = true;
        var rOverride = CoreConfigBuilder.DescribeEffectiveDnsForHost(profileA, sOverride, "sub.plus.example", "DIRECT");
        Assert.Equal("223.5.5.5", rOverride.Resolver);
        Assert.True(CoreConfigBuilder.EffectiveDnsCacheBuildCount > builds);
        builds = CoreConfigBuilder.EffectiveDnsCacheBuildCount;

        // 3. Changing ClashMode invalidates cache
        var sDirectMode = settings.Clone();
        sDirectMode.ClashMode = "direct";
        _ = CoreConfigBuilder.DescribeEffectiveDnsForHost(profileA, sDirectMode, "sub.plus.example", "DIRECT");
        Assert.True(CoreConfigBuilder.EffectiveDnsCacheBuildCount > builds);
        builds = CoreConfigBuilder.EffectiveDnsCacheBuildCount;

        // 4. Changing MainConfigYaml invalidates cache and applies custom dns/hosts
        var sMainCfg = settings.Clone();
        sMainCfg.MainConfigYaml = "dns:\n  direct-nameserver:\n    - https://custom-main.example/dns-query\n";
        var rMain = CoreConfigBuilder.DescribeEffectiveDnsForHost(profileA, sMainCfg, "sub.plus.example", "DIRECT");
        Assert.Equal("https://custom-main.example/dns-query", rMain.Resolver);
        Assert.True(CoreConfigBuilder.EffectiveDnsCacheBuildCount > builds);
        builds = CoreConfigBuilder.EffectiveDnsCacheBuildCount;

        // Second call with same MainConfigYaml hits cache
        var rMain2 = CoreConfigBuilder.DescribeEffectiveDnsForHost(profileA, sMainCfg, "other.example", "DIRECT");
        Assert.Equal("https://custom-main.example/dns-query", rMain2.Resolver);
        Assert.Equal(builds, CoreConfigBuilder.EffectiveDnsCacheBuildCount);

        // 5. Changing profile instance invalidates cache and returns profileB's policy
        var rProfB = CoreConfigBuilder.DescribeEffectiveDnsForHost(profileB, settings, "sub.plus.example", "DIRECT");
        Assert.Equal("https://profile-b-dns.internal/dns-query#DIRECT", rProfB.Resolver);
        Assert.True(CoreConfigBuilder.EffectiveDnsCacheBuildCount > builds);
        builds = CoreConfigBuilder.EffectiveDnsCacheBuildCount;

        // 6. Changing EnableTun, DnsLocal, DnsRemote, UseBuiltinRules, RuleOverrides invalidates cache
        var sTunOff = settings.Clone();
        sTunOff.EnableTun = false;
        _ = CoreConfigBuilder.DescribeEffectiveDnsForHost(profileB, sTunOff, "sub.plus.example", "DIRECT");
        Assert.True(CoreConfigBuilder.EffectiveDnsCacheBuildCount > builds);
        builds = CoreConfigBuilder.EffectiveDnsCacheBuildCount;

        var sLocal = settings.Clone();
        sLocal.DnsLocal = "119.29.29.29";
        _ = CoreConfigBuilder.DescribeEffectiveDnsForHost(profileB, sLocal, "sub.plus.example", "DIRECT");
        Assert.True(CoreConfigBuilder.EffectiveDnsCacheBuildCount > builds);
        builds = CoreConfigBuilder.EffectiveDnsCacheBuildCount;

        var sBuiltin = settings.Clone();
        sBuiltin.UseBuiltinRules = true;
        _ = CoreConfigBuilder.DescribeEffectiveDnsForHost(profileB, sBuiltin, "sub.plus.example", "DIRECT");
        Assert.True(CoreConfigBuilder.EffectiveDnsCacheBuildCount > builds);
        builds = CoreConfigBuilder.EffectiveDnsCacheBuildCount;

        var sRuleOv = settings.Clone();
        sRuleOv.RuleOverrides["CustomGroup"] = "direct";
        _ = CoreConfigBuilder.DescribeEffectiveDnsForHost(profileB, sRuleOv, "sub.plus.example", "DIRECT");
        Assert.True(CoreConfigBuilder.EffectiveDnsCacheBuildCount > builds);
    }

    [Fact]
    public void DescribeEffectiveDnsForHost_ConcurrentLookups_AreThreadSafeAndBounded()
    {
        var profile = CreateRichDnsProfile("concurrent");
        var settings = new AppSettings
        {
            EnableTun = true,
            UseProfileDns = true,
            EnableDnsOverride = false,
            ClashMode = "rule"
        };

        // Prime once
        _ = CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "sub.plus.example", "DIRECT");
        var buildsBefore = CoreConfigBuilder.EffectiveDnsCacheBuildCount;

        var hosts = new[]
        {
            "exact.node.example",
            "sub.plus.example",
            "a.b.star.example",
            "sub.dot.example",
            "api-v2.cdn.example",
            "alias.entry.example",
            "a.ip-wild.example"
        };

        Parallel.For(0, 200, i =>
        {
            var host = hosts[i % hosts.Length];
            var res = CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, host, "DIRECT");
            Assert.False(string.IsNullOrWhiteSpace(res.Resolver));
        });

        Assert.Equal(buildsBefore, CoreConfigBuilder.EffectiveDnsCacheBuildCount);
    }

    [Fact]
    public void LargeProfile_DnsBuildAndCachedLookups_StayWithinBoundedLatency()
    {
        const int nodeCount = 500;
        const int policyCount = 200;
        const int hostCount = 150;

        var nodes = new List<ProxyNode>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            nodes.Add(new ProxyNode
            {
                Name = $"N-{i:D4}",
                Type = "trojan",
                Server = i % 5 == 0 ? $"alias-{i % 50}.edge.internal" : $"node-{i}.edge{i % 25}.corp.example",
                Port = 443,
                Password = $"pw-{i}"
            });
        }

        var nsPolicies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (var i = 0; i < policyCount; i++)
        {
            var key = i % 20 == 19
                ? $"api-*.cdn{i}.example.org"
                : (i % 4) switch
                {
                    0 => $"+.svc{i}.corp.internal",
                    1 => $"*.edge{i}.corp.example",
                    2 => $".zone{i}.corp.example",
                    _ => $"node-{i}.edge{i % 25}.corp.example"
                };
            nsPolicies[key] = [i % 3 == 0 ? $"https://dns{i % 8}.corp.internal/dns-query" : "https://223.5.5.5/dns-query"];
        }

        var hosts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (var i = 0; i < hostCount; i++)
        {
            if (i < 50)
            {
                hosts[$"alias-{i}.edge.internal"] = [$"hop-{i}.edge.internal"];
            }
            else if (i < 100)
            {
                var idx = i - 50;
                hosts[$"hop-{idx}.edge.internal"] = [$"10.10.0.{idx + 1}"];
            }
            else
            {
                hosts[$"+.static{i}.corp.internal"] = [$"10.20.0.{(i - 100) + 1}"];
            }
        }

        var profile = new HydratedSubscription
        {
            Id = "regression-large-dns",
            Name = "Regression Large DNS",
            Format = "clash",
            Nodes = nodes,
            ClashDns = new ProfileDnsConfig
            {
                DefaultNameserver = ["223.5.5.5"],
                ProxyServerNameserver = ["https://dns0.corp.internal/dns-query"],
                Nameserver = ["https://dns1.corp.internal/dns-query", "https://223.5.5.5/dns-query"],
                NameserverPolicy = nsPolicies
            },
            ClashHosts = hosts
        };
        var settings = new AppSettings { EnableTun = true, UseProfileDns = true, EnableDnsOverride = false, ClashMode = "rule" };
        var opts = new CoreConfigBuildOptions { Settings = settings, HasGeoData = true };

        // Warmup
        _ = CoreConfigBuilder.Build(profile, opts);
        _ = CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, "app.svc0.corp.internal", "DIRECT");
        var buildsBefore = CoreConfigBuilder.EffectiveDnsCacheBuildCount;

        var tBuild = Stopwatch.GetTimestamp();
        var built = CoreConfigBuilder.Build(profile, opts);
        var buildMs = Stopwatch.GetElapsedTime(tBuild).TotalMilliseconds;
        Assert.Equal(nodeCount, built.GeneratedNodes);

        var tLookup = Stopwatch.GetTimestamp();
        for (var i = 0; i < 50; i++)
        {
            var res = CoreConfigBuilder.DescribeEffectiveDnsForHost(profile, settings, $"app.svc{(i * 4) % policyCount}.corp.internal", "DIRECT");
            Assert.False(string.IsNullOrEmpty(res.Resolver));
        }
        var lookup50Ms = Stopwatch.GetElapsedTime(tLookup).TotalMilliseconds;

        Assert.Equal(buildsBefore, CoreConfigBuilder.EffectiveDnsCacheBuildCount);
        Assert.True(buildMs < 100.0, $"Expected indexed CoreConfigBuilder.Build < 100ms, got {buildMs:0.00}ms.");
        Assert.True(lookup50Ms < 25.0, $"Expected 50 cached DescribeEffectiveDnsForHost calls < 25ms, got {lookup50Ms:0.00}ms.");
    }
}
