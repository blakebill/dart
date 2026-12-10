using System.Diagnostics;
using System.Globalization;
using System.Text;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Smart;
using Dart.Core.Storage;
using Xunit;

namespace Dart.Tests;

public sealed class HotPathBenchmarkTests : IDisposable
{
    private readonly string _tempDir;

    public HotPathBenchmarkTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dart-bench-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static double MeasureMedianMs(Action action, int warmup, int runs)
    {
        for (var i = 0; i < warmup; i++) action();
        var samples = new double[runs];
        for (var i = 0; i < runs; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            action();
            samples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        Array.Sort(samples);
        return Math.Round(samples[runs / 2], 3);
    }

    private static async Task<double> MeasureMedianMsAsync(Func<Task> action, int warmup, int runs)
    {
        for (var i = 0; i < warmup; i++) await action();
        var samples = new double[runs];
        for (var i = 0; i < runs; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            await action();
            samples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        Array.Sort(samples);
        return Math.Round(samples[runs / 2], 3);
    }

    [Fact]
    public async Task HotPaths_MeasureThroughputAndVerifyCorrectness()
    {
        var results = new Dictionary<string, double>(StringComparer.Ordinal);
        var regions = new[] { "🇭🇰 香港", "🇯🇵 日本", "🇺🇸 美国", "🇸🇬 新加坡", "🇬🇧 London", "🇩🇪 Frankfurt", "🇹🇼 台湾", "🇰🇷 Seoul" };

        // 1. Realistic Clash YAML (500 proxies + 50,000 rules + DNS policies)
        var yamlSb = new StringBuilder(3_200_000);
        yamlSb.Append("""
            mixed-port: 7890
            dns:
              enable: true
              default-nameserver: [223.5.5.5, 119.29.29.29]
              nameserver: [https://223.5.5.5/dns-query, https://1.1.1.1/dns-query]
              nameserver-policy:
                '+.corp.internal,+.office.internal': [https://dns.corp.internal/dns-query]
                '+.overseas.example': [https://1.1.1.1/dns-query#h3=true]
            proxies:
            """).Append('\n');
        for (var i = 0; i < 500; i++)
        {
            var reg = regions[i % regions.Length];
            if (i % 4 == 0)
            {
                yamlSb.Append("  - { name: \"").Append(reg).Append(" VLESS-").Append(i)
                    .Append("\", type: vless, server: vless").Append(i).Append(".edge.example, port: 443, uuid: 00000000-0000-0000-0000-000000000001, tls: true, servername: www.microsoft.com, flow: xtls-rprx-vision, reality-opts: { public-key: cHVibGlja2V5MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM, short-id: 0123 } }\n");
            }
            else if (i % 4 == 1)
            {
                yamlSb.Append("  - { name: \"").Append(reg).Append(" Trojan-").Append(i)
                    .Append("\", type: trojan, server: trojan").Append(i).Append(".edge.example, port: 443, password: secret-").Append(i).Append(", sni: edge.example }\n");
            }
            else if (i % 4 == 2)
            {
                yamlSb.Append("  - { name: \"").Append(reg).Append(" SS-").Append(i)
                    .Append("\", type: ss, server: ss").Append(i).Append(".edge.example, port: 8388, cipher: aes-256-gcm, password: pass-").Append(i).Append(" }\n");
            }
            else
            {
                yamlSb.Append("  - name: \"").Append(reg).Append(" VMess-").Append(i).Append("\"\n")
                    .Append("    type: vmess\n    server: vm").Append(i).Append(".edge.example\n    port: 443\n")
                    .Append("    uuid: 00000000-0000-0000-0000-000000000002\n    alterId: 0\n    cipher: auto\n    network: ws\n")
                    .Append("    ws-opts:\n      path: /ws\n      headers:\n        Host: cdn.edge.example\n        X-Ver: 2\n");
            }
        }
        yamlSb.Append("proxy-groups:\n  - name: Main\n    type: select\n    proxies:\n      - DIRECT\n");
        for (var i = 0; i < 40; i++)
            yamlSb.Append("      - \"").Append(regions[i % regions.Length]).Append(" VLESS-").Append(i * 4).Append("\"\n");
        yamlSb.Append("rules:\n");
        for (var i = 0; i < 49_990; i++)
        {
            if (i % 5 == 0)
                yamlSb.Append("  - IP-CIDR,10.").Append((i / 256) % 256).Append('.').Append(i % 256).Append(".0/24,DIRECT,no-resolve\n");
            else
                yamlSb.Append("  - DOMAIN-SUFFIX,svc").Append(i).Append(".example.net,Main\n");
        }
        yamlSb.Append("  - IP-CIDR,198.51.100.0/24,Main,no-resolve\n");
        yamlSb.Append("  - IP-CIDR6,2001:db8:abcd::/48,DIRECT,no-resolve\n");
        yamlSb.Append("  - MATCH,Main\n");
        var largeYaml = yamlSb.ToString();

        ParsedClashDocument? parsed = null;
        results["ClashYamlParse_50kRules_500Nodes"] = MeasureMedianMs(() => parsed = ClashYamlParser.Parse(largeYaml), warmup: 1, runs: 3);
        Assert.NotNull(parsed);
        Assert.Equal(500, parsed!.Nodes.Count);
        Assert.True(parsed.Rules.Count >= 49_993);

        // 2. CoreConfigBuilder.Build (500 nodes + 50,000 rules)
        var profile = new HydratedSubscription
        {
            Id = "bench-sub",
            Name = "Bench Sub",
            Format = "clash",
            Nodes = parsed.Nodes,
            PolicyGroups = parsed.PolicyGroups,
            ClashRules = parsed.Rules,
            ClashDns = parsed.Dns,
            ClashHosts = parsed.Hosts
        };
        var buildOpts = new CoreConfigBuildOptions
        {
            Settings = new AppSettings { UseBuiltinRules = false, EnableTun = true, UseProfileDns = true, ClashMode = "rule" },
            HasGeoData = true
        };
        BuiltCoreConfig? built = null;
        results["CoreConfigBuild_500Nodes_50kRules"] = MeasureMedianMs(() => built = CoreConfigBuilder.Build(profile, buildOpts), warmup: 1, runs: 3);
        Assert.NotNull(built);
        Assert.Equal(500, built!.GeneratedNodes);
        Assert.True(built.GeneratedRules >= 49_990);

        // 3. NodeRegionDetector + PolicyGroupNormalizer.IsInfoPseudoNodeName (2,000 nodes x 20 passes = 40,000 evals)
        var detectNodes = new List<ProxyNode>(2_000);
        var namesPool = new[]
        {
            "🇭🇰 香港 IEPL-01", "🇯🇵 Tokyo Premium 02", "US-LosAngeles-03", "Singapore-SG-04",
            "UK-London-05", "Frankfurt-DE-06", "剩余流量：120GB", "套餐到期：2027-01-01",
            "Taiwan Taipei 07", "Korea Seoul 08", "Australia Sydney 09", "Canada Toronto 10"
        };
        for (var i = 0; i < 2_000; i++)
            detectNodes.Add(new ProxyNode { Name = namesPool[i % namesPool.Length] + $" #{i}", Server = "1.1.1.1", Port = 443 });

        var regHits = 0;
        results["RegionAndPseudoDetect_40kEvals"] = MeasureMedianMs(() =>
        {
            var hits = 0;
            for (var p = 0; p < 20; p++)
            {
                for (var i = 0; i < detectNodes.Count; i++)
                {
                    if (NodeRegionDetector.DetectRegion(detectNodes[i]) != "ZZ") hits++;
                    if (PolicyGroupNormalizer.IsInfoPseudoNodeName(detectNodes[i].Name)) hits++;
                }
            }
            regHits = hits;
        }, warmup: 1, runs: 5);
        Assert.True(regHits > 0);

        // 4. LocalRulesEngine (20k lines) + ShareLinkParser (500 links Base64)
        var ruleSb = new StringBuilder(600_000);
        for (var i = 0; i < 20_000; i++)
        {
            if (i % 4 == 0) ruleSb.Append("DOMAIN-SUFFIX,app").Append(i).Append(".corp.example\n");
            else if (i % 4 == 1) ruleSb.Append("IP-CIDR,172.16.").Append((i / 256) % 256).Append('.').Append(i % 256).Append("/24,no-resolve\n");
            else if (i % 4 == 2) ruleSb.Append("app").Append(i).Append(".site.example\n");
            else ruleSb.Append("IP-ASN,").Append(10000 + i).Append(",no-resolve\n");
        }
        var rawRuleList = ruleSb.ToString();
        var linksSb = new StringBuilder(60_000);
        for (var i = 0; i < 500; i++)
            linksSb.Append("trojan://pass").Append(i).Append("@t").Append(i).Append(".edge.example:443?sni=edge.example#TR-").Append(i).Append('\n');
        var b64Links = Convert.ToBase64String(Encoding.UTF8.GetBytes(linksSb.ToString()));

        int rulesOut = 0, linksOut = 0;
        results["RulesAndShareLinks_20kLines"] = MeasureMedianMs(() =>
        {
            rulesOut = LocalRulesEngine.RuleListToClashRules(rawRuleList, "proxy").Count;
            linksOut = ShareLinkParser.ParseSubscriptionLinks(b64Links).Count;
        }, warmup: 1, runs: 5);
        Assert.Equal(20_000, rulesOut);
        Assert.Equal(500, linksOut);

        // 5. ToolboxService.RedactText (1,500 secrets over 128 KB diagnostic log payload)
        var secrets = new List<string>(1_500);
        for (var i = 0; i < 1_500; i++) secrets.Add($"secretTokenValue_{i:D5}_xyz");
        var logSb = new StringBuilder(140_000);
        for (var i = 0; i < 1_500; i++)
        {
            logSb.Append("[12:00:00] [INF] dial tcp node").Append(i % 50).Append(".example.com:443 auth=");
            if (i % 15 == 0) logSb.Append(secrets[i]);
            else logSb.Append("ok-session-normal-payload-line-data-0123456789");
            logSb.Append('\n');
        }
        var logPayload = logSb.ToString();
        string redacted = "";
        results["SecretRedaction_1500Secrets_128KB"] = MeasureMedianMs(() =>
        {
            redacted = ToolboxService.RedactText(logPayload, secrets);
        }, warmup: 1, runs: 5);
        Assert.DoesNotContain(secrets[0], redacted);
        Assert.Contains("<redacted>", redacted);

        // 6. ToolboxService.InspectRouteAsync (40 offline IP queries against 50,000-rule profile)
        var store = new AppStore(Path.Combine(_tempDir, "bench-store"));
        store.SaveSubscription(profile, makeActiveIfNone: true);
        store.UpdateSettings(s => s.UseBuiltinRules = false);
        using var core = new CoreManager(store);
        using var api = new ClashApiClient();
        var toolbox = new ToolboxService(store, core, api, () => Task.FromResult((profile, built!)));
        RouteInspectResult? lastRoute = null;
        results["RouteInspectEval_50kRules_40Queries"] = await MeasureMedianMsAsync(async () =>
        {
            for (var q = 0; q < 40; q++)
                lastRoute = await toolbox.InspectRouteAsync(q % 2 == 0 ? "198.51.100.42" : "2001:db8:abcd::42");
        }, warmup: 1, runs: 3);
        Assert.NotNull(lastRoute);
        Assert.Equal("IP-CIDR6", lastRoute!.MatchedType);

        // 7. ConnectionSnapshotService + ConnectionAnalytics (1,500 conns x 20 ticks) + SmartSelectionEngine (400 nodes x 50 ticks)
        var snapSvc = new ConnectionSnapshotService(api);
        var rawConns = new List<ConnectionItem>(1_500);
        var nowUtc = new DateTimeOffset(2026, 12, 8, 2, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 1_500; i++)
        {
            rawConns.Add(new ConnectionItem
            {
                Id = $"conn-{i}",
                Start = nowUtc.AddSeconds(-(i % 600)).ToString("O"),
                Upload = 1024L * (i + 1),
                Download = 8192L * (i + 1),
                Rule = i % 3 == 0 ? "DOMAIN-SUFFIX" : "IP-CIDR",
                RulePayload = $"svc{i % 100}.example.com",
                Chains = i % 3 == 0 ? ["DIRECT"] : ["HK-01", "Main"],
                Metadata = new ConnectionMetadata
                {
                    Network = i % 5 == 0 ? "udp" : "tcp",
                    Host = $"host{i % 200}.example.com",
                    DestinationIp = $"198.51.100.{i % 250}",
                    DestinationPort = "443",
                    ProcessPath = $@"C:\Apps\app{i % 25}\worker{i % 25}.exe"
                }
            });
        }

        var smart = new SmartSelectionEngine(Path.Combine(_tempDir, "smart"));
        var smartNodes = parsed.Nodes.Take(400).ToList();
        var smartNames = smartNodes.Select(static n => n.Name).ToList();
        smart.ActivateContext("bench-sub", "https://cp.cloudflare.com/generate_204", smartNodes);
        var baseNow = nowUtc.ToUnixTimeMilliseconds();
        smart.RecordSweep(smartNames.Select((n, i) => new SmartProbeSample(n, 40 + (i % 180), 60 + (i % 200), true)).ToArray(), baseNow);

        string? smartPick = null;
        int aggGroups = 0;
        results["ConnAnalyticsAndSmart_1500Conns_400Nodes"] = MeasureMedianMs(() =>
        {
            for (var t = 0; t < 20; t++)
            {
                var snap = snapSvc.ProcessRawResponse(new ConnectionsResponse
                {
                    DownloadTotal = 10_000_000 + t * 100_000,
                    UploadTotal = 2_000_000 + t * 20_000,
                    Connections = rawConns
                }, baseNow + t * 1000);
                var filtered = new List<ConnectionItem>(snap.Rows.Count);
                foreach (var r in snap.Rows)
                    if (ConnectionAnalytics.MatchesFilters(r, "example", "", "", "")) filtered.Add(r);
                var sorted = ConnectionAnalytics.SortConnections(filtered, "downTotal", true, nowUtc);
                aggGroups = ConnectionAnalytics.AggregateWithCounts(sorted, snap.ClosedRows, true, "process", "", "", "", "").Groups.Count;
            }
            for (var s = 0; s < 50; s++)
                smartPick = smart.ChooseBestNode(smartNames, smartNames[0], nowOverride: baseNow + 25_000 + s * 100);
        }, warmup: 1, runs: 3);
        Assert.NotNull(smartPick);
        Assert.True(aggGroups > 0);

        var outPath = Environment.GetEnvironmentVariable("DART_BENCH_OUT");
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            var sb = new StringBuilder("{\n");
            var idx = 0;
            foreach (var (k, v) in results)
            {
                if (idx++ > 0) sb.Append(",\n");
                sb.Append("  \"").Append(k).Append("\": ").Append(v.ToString("0.###", CultureInfo.InvariantCulture));
            }
            sb.Append("\n}\n");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
        }
    }
}
