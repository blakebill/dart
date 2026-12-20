using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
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

    private sealed record TxBenchRow(
        int DatasetN, string Workload, double CloneP50Ms, double PersistP50Ms, double LockHoldP50Ms,
        double AllocP50Kb, double TotalP50Ms, double TotalP95Ms, double ClonePctOfTotal);

    private static double Percentile(double[] values, double p)
    {
        var copy = (double[])values.Clone();
        Array.Sort(copy);
        if (copy.Length == 0) return 0;
        var idx = p == 0.5 ? copy.Length / 2 : Math.Clamp((int)Math.Ceiling(p * copy.Length) - 1, 0, copy.Length - 1);
        return copy[idx];
    }

    private static AppStore SeedSyntheticAppStore(string dir, int localRuleCount, int customNodeCount, int subCount)
    {
        Directory.CreateDirectory(Path.Combine(dir, "profiles"));
        Directory.CreateDirectory(Path.Combine(dir, "remote-rules"));
        var idx = new AppStoreIndex
        {
            SchemaVersion = AppStore.CurrentSchemaVersion,
            Settings = new AppSettings(),
            ActiveSub = subCount > 0 ? "sub-0000" : null,
            Selected = AppConstants.SmartGroup,
            NextObjectGeneration = subCount + 1,
            SettingsRevision = 1,
            SelectionRevision = 1,
            LocalRulesRevision = 1,
            LocalRules = new List<LocalRuleRecord>(localRuleCount),
            CustomNodes = new List<CustomNodeRecord>(customNodeCount),
            Subscriptions = new List<SubscriptionIndexEntry>(subCount)
        };
        for (var i = 0; i < localRuleCount; i++)
        {
            var matchType = (i % 3) switch { 0 => "domain_suffix", 1 => "ip_cidr", _ => "process_name" };
            var target = (i % 3) switch { 0 => "direct", 1 => "proxy", _ => "reject" };
            List<string> vals = matchType switch
            {
                "domain_suffix" => [$"svc{i}-a.example.com", $"svc{i}-b.example.com", $"svc{i}-c.example.com"],
                "ip_cidr" => [$"10.{(i / 256) % 256}.{i % 256}.0/24", $"172.16.{i % 256}.0/24"],
                _ => [$"app{i}.exe", $"worker{i}.exe"]
            };
            idx.LocalRules.Add(new LocalRuleRecord
            {
                Id = $"lr-{i:D5}", Name = $"Local Rule Group {i}", Mode = "structured",
                MatchType = matchType, Target = target, Values = vals, Rules = [], Enabled = true
            });
        }
        for (var i = 0; i < customNodeCount; i++)
        {
            idx.CustomNodes.Add(new CustomNodeRecord
            {
                Id = $"cn-{i:D5}", Enabled = true, UpdatedAt = 1_700_000_000_000L + i,
                Node = new ProxyNode
                {
                    Name = $"Custom Node {i:D5}", Type = "ss", Server = $"ss{i}.edge.example.com",
                    Port = 8388, Cipher = "aes-256-gcm", Password = $"pass-{i:D5}", CustomNodeId = $"cn-{i:D5}"
                }
            });
        }
        for (var i = 0; i < subCount; i++)
        {
            idx.Subscriptions.Add(new SubscriptionIndexEntry
            {
                Id = $"sub-{i:D4}", Name = $"Provider Profile {i:D4}", Url = $"https://provider{i}.example.com/sub?id={i}",
                Format = "clash", AutoUpdateMinutes = 720, UpdatedAt = 1_700_000_000_000L + i,
                ConfigHash = $"hash-{i:D6}", NodeCount = 120, ProviderCount = 2,
                ObjectGeneration = i + 1, MetadataRevision = 1, SourceRevision = 1, ContentRevision = 1,
                DataFile = $"sub-{i:D4}.json", RawFile = $"sub-{i:D4}.raw",
                UserInfo = new SubscriptionUserInfo { Upload = 1_000_000L * (i + 1), Download = 5_000_000L * (i + 1), Total = 100_000_000_000L, Expire = 1_800_000_000L },
                FallbackNodes = [new FallbackNodeEntry { Name = $"HK-{i}", Fingerprint = $"fp-{i}" }]
            });
        }
        var json = JsonSerializer.Serialize(idx, DartJsonContext.Default.AppStoreIndex);
        File.WriteAllText(Path.Combine(dir, "config.json"), json, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "config.json.bak"), json, new UTF8Encoding(false));
        var store = new AppStore(dir);
        Assert.Equal(localRuleCount, store.ListLocalRules().Count);
        Assert.Equal(customNodeCount, store.ListCustomNodes().Count);
        Assert.Equal(subCount, store.ListSubscriptions().Count);
        return store;
    }

    private static List<ProxyNode> BuildBatch20(int batchId)
    {
        var list = new List<ProxyNode>(20);
        for (var j = 0; j < 20; j++)
        {
            list.Add(new ProxyNode
            {
                Name = $"BatchNode-{batchId:D3}-{j:D2}", Type = "ss",
                Server = $"batch{batchId}-{j}.edge.example.com", Port = 8388,
                Cipher = "aes-256-gcm", Password = $"bpw-{batchId}-{j}"
            });
        }
        return list;
    }

    [Fact]
    public void AppStore_TransactionSnapshotBenchmark_100_1000_10000()
    {
        var scales = new (int N, int LocalRules, int CustomNodes, int Subs, int Runs)[]
        {
            (100, 70, 20, 10, 15),
            (1_000, 700, 200, 100, 15),
            (10_000, 8_600, 1_100, 300, 11)
        };
        const int warmup = 3;
        var rows = new List<TxBenchRow>(scales.Length * 3);

        TxBenchRow Measure(int n, string workload, int runs, Action<int> op)
        {
            for (var w = 0; w < warmup; w++) op(w);
            var clone = new double[runs];
            var persist = new double[runs];
            var lockHold = new double[runs];
            var allocKb = new double[runs];
            var total = new double[runs];
            for (var r = 0; r < runs; r++)
            {
                op(warmup + r);
                var t = AppStore.LastTransactionTimingForTest;
                clone[r] = t.CloneMs;
                persist[r] = t.PersistMs;
                lockHold[r] = t.LockHoldMs;
                allocKb[r] = t.AllocatedBytes / 1024.0;
                total[r] = t.TotalMs;
            }
            var cloneP50 = Math.Round(Percentile(clone, 0.5), 3);
            var persistP50 = Math.Round(Percentile(persist, 0.5), 3);
            var lockP50 = Math.Round(Percentile(lockHold, 0.5), 3);
            var allocP50 = Math.Round(Percentile(allocKb, 0.5), 1);
            var totalP50 = Math.Round(Percentile(total, 0.5), 3);
            var totalP95 = Math.Round(Percentile(total, 0.95), 3);
            var clonePct = totalP50 > 0 ? Math.Round((cloneP50 / totalP50) * 100.0, 2) : 0.0;
            var row = new TxBenchRow(n, workload, cloneP50, persistP50, lockP50, allocP50, totalP50, totalP95, clonePct);
            Assert.True(row.TotalP50Ms > 0);
            Assert.True(row.PersistP50Ms > 0);
            Assert.True(row.LockHoldP50Ms >= row.CloneP50Ms);
            Assert.True(row.TotalP95Ms >= row.TotalP50Ms);
            return row;
        }

        AppStore.EnableTransactionTimingForTest = true;
        try
        {
            foreach (var (n, lr, cn, sub, runs) in scales)
            {
                var scaleDir = Path.Combine(_tempDir, $"tx-bench-{n}");
                var store = SeedSyntheticAppStore(scaleDir, lr, cn, sub);

                rows.Add(Measure(n, "SingleFieldEdit", runs,
                    iter => store.UpdateSettings(s => s.MixedPort = 7890 + (iter % 100))));

                rows.Add(Measure(n, "SingleRuleMigration", runs, iter =>
                {
                    var res = store.ApplyQuickLocalRule("domain_suffix", "bench-hop.example.org", iter % 2 == 0 ? "reject" : "direct");
                    Assert.True(res.Plan.Changed);
                }));

                rows.Add(Measure(n, "BatchUpdate_20Nodes", runs, iter =>
                {
                    var saved = store.SaveCustomNodesBatch(BuildBatch20(iter));
                    Assert.Equal(20, saved.Count);
                }));
            }
        }
        finally
        {
            AppStore.EnableTransactionTimingForTest = false;
        }

        var envHeader = $"Env: {RuntimeInformation.OSDescription} | {RuntimeInformation.FrameworkDescription} | " +
            $"{RuntimeInformation.ProcessArchitecture} | Cores={Environment.ProcessorCount}";
        var md = new StringBuilder();
        md.AppendLine(envHeader);
        md.AppendLine("| Dataset (N) | Workload | Clone P50 (ms) | Persist P50 (ms) | LockHold P50 (ms) | Alloc P50 (KB) | Total P50 (ms) | Total P95 (ms) | Clone % of Total |");
        md.AppendLine("|---:|---|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var r in rows)
        {
            md.AppendFormat(CultureInfo.InvariantCulture,
                "| {0:N0} | {1} | {2:0.000} | {3:0.000} | {4:0.000} | {5:0.0} | {6:0.000} | {7:0.000} | {8:0.00}% |\n",
                r.DatasetN, r.Workload, r.CloneP50Ms, r.PersistP50Ms, r.LockHoldP50Ms,
                r.AllocP50Kb, r.TotalP50Ms, r.TotalP95Ms, r.ClonePctOfTotal);
        }
        var tableText = md.ToString();
        Console.WriteLine(tableText);

        var outPath = Environment.GetEnvironmentVariable("DART_TX_BENCH_OUT");
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            if (outPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                File.WriteAllText(outPath, tableText, new UTF8Encoding(false));
            }
            else
            {
                var js = new StringBuilder("{\n");
                js.Append("  \"environment\": \"").Append(envHeader.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append("\",\n");
                js.Append("  \"rows\": [\n");
                for (var i = 0; i < rows.Count; i++)
                {
                    var r = rows[i];
                    js.AppendFormat(CultureInfo.InvariantCulture,
                        "    {{ \"datasetN\": {0}, \"workload\": \"{1}\", \"cloneP50Ms\": {2:0.###}, \"persistP50Ms\": {3:0.###}, " +
                        "\"lockHoldP50Ms\": {4:0.###}, \"allocP50Kb\": {5:0.#}, \"totalP50Ms\": {6:0.###}, \"totalP95Ms\": {7:0.###}, \"clonePctOfTotal\": {8:0.##} }}{9}\n",
                        r.DatasetN, r.Workload, r.CloneP50Ms, r.PersistP50Ms, r.LockHoldP50Ms,
                        r.AllocP50Kb, r.TotalP50Ms, r.TotalP95Ms, r.ClonePctOfTotal, i + 1 < rows.Count ? "," : "");
                }
                js.Append("  ]\n}\n");
                File.WriteAllText(outPath, js.ToString(), new UTF8Encoding(false));
            }
        }
    }
}
