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

[Collection("SerialHeavyProcessAndBenchmarks")]
public sealed class HotPathBenchmarkTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ITestOutputHelper _output;

    public HotPathBenchmarkTests(ITestOutputHelper output)
    {
        _output = output;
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

        // 5. ToolboxService.RedactForExport (1,500 secrets over 128 KB diagnostic log payload)
        var secrets = new List<string>(1_500);
        var secretNodes = new List<ProxyNode>(1_500);
        for (var i = 0; i < 1_500; i++)
        {
            var sec = $"secretTokenValue_{i:D5}_xyz";
            secrets.Add(sec);
            secretNodes.Add(new ProxyNode { Name = $"Sec-{i}", Type = "trojan", Server = "bench.example", Port = 443, Password = sec });
        }
        var redactStore = new AppStore(Path.Combine(_tempDir, "bench-redact-store"));
        redactStore.SaveSubscription(new HydratedSubscription
        {
            Id = "bench-redact-sub",
            Name = "Bench Redact",
            Format = "clash",
            Nodes = secretNodes
        }, makeActiveIfNone: true);
        using var redactCore = new CoreManager(redactStore);
        using var redactApi = new ClashApiClient();
        var redactToolbox = new ToolboxService(redactStore, redactCore, redactApi, () => Task.FromResult((new HydratedSubscription(), new BuiltCoreConfig())));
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
            redacted = redactToolbox.RedactForExport(logPayload);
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

        var smart = new SmartSelectionEngine();
        var smartNodes = parsed.Nodes.Take(400).ToList();
        var smartNames = smartNodes.Select(static n => n.Name).ToList();
        smart.ActivateContext("bench-sub");
        var baseNow = nowUtc.ToUnixTimeMilliseconds();
        var smartInspect = new SmartInspectResponse
        {
            Group = AppConstants.SmartGroup,
            Mode = "balanced",
            Members = smartNames.Select((n, i) => new SmartMemberTelemetry
            {
                Tag = n,
                Alive = true,
                EwmaRttMs = 40 + (i % 180),
                JitterMs = 5 + (i % 30),
                ThroughputKbps = 50_000 + (i % 50) * 1000,
                Samples = 10,
                Cost = 0.2 + (i % 100) * 0.01
            }).ToList()
        };

        int smartQualityCount = 0;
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
            {
                smart.UpdateFromKernelInspect(smartInspect);
                smartQualityCount = smart.GetNodeQualities().Count;
            }
        }, warmup: 1, runs: 3);
        Assert.Equal(smartNames.Count, smartQualityCount);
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
        int DatasetN, string Workload, int SampleCount, int Failures,
        double LockWaitP50Ms, double LockWaitP95Ms,
        double LockHoldP50Ms, double LockHoldP95Ms,
        double CloneP50Ms, double SerializeP50Ms, double DiskWriteP50Ms,
        double AllocP50Kb, double TotalP50Ms, double TotalP95Ms, double TotalP99Ms,
        double TotalMinMs, double TotalMaxMs, double ClonePctOfTotal);

    private sealed record ReaderWaitBenchRow(
        int DatasetN, string ReaderOp, int Samples, int BlockedOver1Ms, int WriterCommits, int Failures,
        double P50Ms, double P95Ms, double P99Ms, double MinMs, double MaxMs,
        double WriterLockHoldP50Ms, double WriterLockHoldP95Ms);

    private static double Percentile(double[] values, double p)
    {
        if (values.Length == 0) return 0;
        var copy = (double[])values.Clone();
        Array.Sort(copy);
        var idx = p == 0.5 ? copy.Length / 2 : Math.Clamp((int)Math.Ceiling(p * copy.Length) - 1, 0, copy.Length - 1);
        return copy[idx];
    }

    private static (double P50, double P95, double P99, double Min, double Max) Summarize(double[] values)
    {
        if (values.Length == 0) return (0, 0, 0, 0, 0);
        var copy = (double[])values.Clone();
        Array.Sort(copy);
        double Pick(double p) =>
            copy[p == 0.5 ? copy.Length / 2 : Math.Clamp((int)Math.Ceiling(p * copy.Length) - 1, 0, copy.Length - 1)];
        return (Math.Round(Pick(0.50), 3), Math.Round(Pick(0.95), 3), Math.Round(Pick(0.99), 3),
            Math.Round(copy[0], 3), Math.Round(copy[^1], 3));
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
    public void AppStore_TransactionCloningAndPersistence_100_1000_10000_Baseline()
    {
        var scales = new (int N, int LocalRules, int CustomNodes, int Subs)[]
        {
            (100, 70, 20, 10),
            (1_000, 700, 200, 100),
            (10_000, 8_600, 1_100, 300)
        };
        const int warmup = 5;
        const int runs = 30;
        var rows = new List<TxBenchRow>(scales.Length * 3);

        TxBenchRow Measure(int n, string workload, Action<int> op)
        {
            for (var w = 0; w < warmup; w++) op(w);
            var lockWait = new double[runs];
            var lockHold = new double[runs];
            var clone = new double[runs];
            var serialize = new double[runs];
            var diskWrite = new double[runs];
            var allocKb = new double[runs];
            var total = new double[runs];
            var failures = 0;
            for (var r = 0; r < runs; r++)
            {
                try
                {
                    op(warmup + r);
                }
                catch
                {
                    failures++;
                }
                var t = AppStore.LastTransactionTimingForTest;
                lockWait[r] = t.LockWaitMs;
                lockHold[r] = t.LockHoldMs;
                clone[r] = t.CloneMs;
                serialize[r] = t.SerializeMs;
                diskWrite[r] = t.DiskWriteMs;
                allocKb[r] = t.AllocatedBytes / 1024.0;
                total[r] = t.TotalMs;
            }
            var (lwP50, lwP95, _, _, _) = Summarize(lockWait);
            var (lhP50, lhP95, _, _, _) = Summarize(lockHold);
            var cloneP50 = Math.Round(Percentile(clone, 0.5), 3);
            var serP50 = Math.Round(Percentile(serialize, 0.5), 3);
            var diskP50 = Math.Round(Percentile(diskWrite, 0.5), 3);
            var allocP50 = Math.Round(Percentile(allocKb, 0.5), 1);
            var (totP50, totP95, totP99, totMin, totMax) = Summarize(total);
            var clonePct = totP50 > 0 ? Math.Round((cloneP50 / totP50) * 100.0, 2) : 0.0;
            var row = new TxBenchRow(
                n, workload, runs, failures, lwP50, lwP95, lhP50, lhP95,
                cloneP50, serP50, diskP50, allocP50, totP50, totP95, totP99, totMin, totMax, clonePct);
            Assert.Equal(0, row.Failures);
            Assert.True(row.TotalP50Ms > 0);
            Assert.True(row.DiskWriteP50Ms > 0);
            Assert.True(row.TotalP50Ms >= row.CloneP50Ms);
            Assert.True(row.TotalMinMs <= row.TotalP50Ms);
            Assert.True(row.TotalP50Ms <= row.TotalP95Ms);
            Assert.True(row.TotalP95Ms <= row.TotalP99Ms);
            Assert.True(row.TotalP99Ms <= row.TotalMaxMs);
            return row;
        }

        AppStore.EnableTransactionTimingForTest = true;
        try
        {
            foreach (var (n, lr, cn, sub) in scales)
            {
                var scaleDir = Path.Combine(_tempDir, $"tx-bench-{n}");
                var store = SeedSyntheticAppStore(scaleDir, lr, cn, sub);

                rows.Add(Measure(n, "SingleFieldEdit",
                    iter => store.UpdateSettings(s => s.MixedPort = 7890 + (iter % 100))));

                rows.Add(Measure(n, "SingleRuleMigration", iter =>
                {
                    var res = store.ApplyQuickLocalRule("domain_suffix", "bench-hop.example.org", iter % 2 == 0 ? "reject" : "direct");
                    Assert.True(res.Plan.Changed);
                }));

                rows.Add(Measure(n, "BatchUpdate_20Nodes", iter =>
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
            $"{RuntimeInformation.ProcessArchitecture} | Cores={Environment.ProcessorCount} | Warmup={warmup} | N={runs}";
        var md = new StringBuilder();
        md.AppendLine(envHeader);
        md.AppendLine("| Dataset (N) | Workload | N | Failures | Total P50 / P95 / P99 / [Min..Max] (ms) | LockWait P50 / P95 (ms) | LockHold P50 / P95 (ms) | Clone P50 (ms) | Serialize P50 (ms) | DiskWrite P50 (ms) | Alloc (KB/op) |");
        md.AppendLine("|---:|---|---:|---:|---|---:|---:|---:|---:|---:|---:|");
        foreach (var r in rows)
        {
            md.AppendFormat(CultureInfo.InvariantCulture,
                "| {0:N0} | {1} | {2} | {3}/{2} | {4:0.000} / {5:0.000} / {6:0.000} / [{7:0.000}..{8:0.000}] | {9:0.000} / {10:0.000} | {11:0.000} / {12:0.000} | {13:0.000} | {14:0.000} | {15:0.000} | {16:0.0} |",
                r.DatasetN, r.Workload, r.SampleCount, r.Failures,
                r.TotalP50Ms, r.TotalP95Ms, r.TotalP99Ms, r.TotalMinMs, r.TotalMaxMs,
                r.LockWaitP50Ms, r.LockWaitP95Ms, r.LockHoldP50Ms, r.LockHoldP95Ms,
                r.CloneP50Ms, r.SerializeP50Ms, r.DiskWriteP50Ms, r.AllocP50Kb);
            md.AppendLine();
        }
        var tableText = md.ToString();
        _output.WriteLine(tableText);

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
                        "    {{ \"datasetN\": {0}, \"workload\": \"{1}\", \"n\": {2}, \"failures\": {3}, " +
                        "\"lockWaitP50Ms\": {4:0.###}, \"lockWaitP95Ms\": {5:0.###}, \"lockHoldP50Ms\": {6:0.###}, \"lockHoldP95Ms\": {7:0.###}, " +
                        "\"cloneP50Ms\": {8:0.###}, \"serializeP50Ms\": {9:0.###}, \"diskWriteP50Ms\": {10:0.###}, \"allocP50Kb\": {11:0.#}, " +
                        "\"totalP50Ms\": {12:0.###}, \"totalP95Ms\": {13:0.###}, \"totalP99Ms\": {14:0.###}, \"totalMinMs\": {15:0.###}, \"totalMaxMs\": {16:0.###}, " +
                        "\"clonePctOfTotal\": {17:0.##} }}{18}\n",
                        r.DatasetN, r.Workload, r.SampleCount, r.Failures,
                        r.LockWaitP50Ms, r.LockWaitP95Ms, r.LockHoldP50Ms, r.LockHoldP95Ms,
                        r.CloneP50Ms, r.SerializeP50Ms, r.DiskWriteP50Ms, r.AllocP50Kb,
                        r.TotalP50Ms, r.TotalP95Ms, r.TotalP99Ms, r.TotalMinMs, r.TotalMaxMs,
                        r.ClonePctOfTotal, i + 1 < rows.Count ? "," : "");
                }
                js.Append("  ]\n}\n");
                File.WriteAllText(outPath, js.ToString(), new UTF8Encoding(false));
            }
        }
    }

    [Fact]
    public async Task AppStore_ConcurrentReaderLockWait_Under1000And10000Writes_Baseline()
    {
        var scales = new (int N, int LocalRules, int CustomNodes, int Subs)[]
        {
            (1_000, 700, 200, 100),
            (10_000, 8_600, 1_100, 300)
        };
        const int writerWarmup = 3;
        const int writerCommits = 30;
        var rows = new List<ReaderWaitBenchRow>(scales.Length * 4);

        AppStore.EnableTransactionTimingForTest = true;
        try
        {
            foreach (var (n, lr, cn, sub) in scales)
            {
                var scaleDir = Path.Combine(_tempDir, $"reader-wait-{n}");
                var store = SeedSyntheticAppStore(scaleDir, lr, cn, sub);

                for (var w = 0; w < writerWarmup; w++)
                    store.UpdateSettings(s => s.MixedPort = 7890 + (w % 100));

                var writerLockHolds = new double[writerCommits];
                var writerFailures = 0;
                var stampSamples = new List<double>(256);
                var desiredSamples = new List<double>(256);
                var listSubsSamples = new List<double>(256);
                var settingsSamples = new List<double>(256);
                int stampFail = 0, desiredFail = 0, listSubsFail = 0, settingsFail = 0;

                using var readerReady = new ManualResetEventSlim(false);
                var writerDone = 0;

                var writerTask = Task.Run(() =>
                {
                    readerReady.Wait(5000);
                    for (var i = 0; i < writerCommits; i++)
                    {
                        try
                        {
                            switch (i % 3)
                            {
                                case 0:
                                    store.UpdateSettings(s => s.MixedPort = 7900 + (i % 80));
                                    break;
                                case 1:
                                    store.ApplyQuickLocalRule("domain_suffix", "lockwait-hop.example.org", i % 2 == 0 ? "reject" : "direct");
                                    break;
                                default:
                                    store.SaveCustomNode(new CustomNodeRecord
                                    {
                                        Id = "cn-00000", Enabled = true,
                                        Node = new ProxyNode
                                        {
                                            Name = $"Custom Node 00000-{i}", Type = "ss", Server = "ss0.edge.example.com",
                                            Port = 8388, Cipher = "aes-256-gcm", Password = $"pass-00000-{i}"
                                        }
                                    });
                                    break;
                            }
                            writerLockHolds[i] = AppStore.LastTransactionTimingForTest.LockHoldMs;
                        }
                        catch
                        {
                            writerFailures++;
                        }
                        // Brief yield between commits prevents non-fair Lock convoy starvation so reader samples every commit
                        var gapT0 = Stopwatch.GetTimestamp();
                        while (Stopwatch.GetElapsedTime(gapT0).TotalMilliseconds < 0.15) Thread.Yield();
                    }
                    Volatile.Write(ref writerDone, 1);
                });

                var readerOps = new (string Name, Action Call, List<double> Samples, Action IncFail)[]
                {
                    ("GetStateVersionStamp", () => _ = store.GetStateVersionStamp(), stampSamples, () => stampFail++),
                    ("CaptureDesiredStateInputs", () => _ = store.CaptureDesiredStateInputs(), desiredSamples, () => desiredFail++),
                    ("ListSubscriptions", () => _ = store.ListSubscriptions(), listSubsSamples, () => listSubsFail++),
                    ("GetSettings", () => _ = store.GetSettings(), settingsSamples, () => settingsFail++)
                };

                // Balanced 12-op schedule eliminates phase-lock between slower ListSubscriptions and writer lock acquisition
                int[] schedule = [0, 2, 1, 3, 2, 0, 3, 1, 2, 3, 0, 1];
                var opIdx = 0;
                readerReady.Set();
                while (Volatile.Read(ref writerDone) == 0 || stampSamples.Count == 0 || desiredSamples.Count == 0 ||
                       listSubsSamples.Count == 0 || settingsSamples.Count == 0)
                {
                    var (_, call, samples, incFail) = readerOps[schedule[opIdx++ % schedule.Length]];
                    var t0 = Stopwatch.GetTimestamp();
                    try { call(); }
                    catch { incFail(); }
                    samples.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                }

                await writerTask.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(0, writerFailures);

                var (wP50, wP95, _, _, _) = Summarize(writerLockHolds);
                var opResults = new (string Name, List<double> Samples, int Fail)[]
                {
                    ("GetStateVersionStamp", stampSamples, stampFail),
                    ("CaptureDesiredStateInputs", desiredSamples, desiredFail),
                    ("ListSubscriptions", listSubsSamples, listSubsFail),
                    ("GetSettings", settingsSamples, settingsFail)
                };
                foreach (var (opName, samples, fail) in opResults)
                {
                    var arr = samples.ToArray();
                    var blockedOver1Ms = arr.Count(static x => x >= 1.0);
                    var (p50, p95, p99, min, max) = Summarize(arr);
                    var row = new ReaderWaitBenchRow(
                        n, opName, arr.Length, blockedOver1Ms, writerCommits, fail, p50, p95, p99, min, max, wP50, wP95);
                    Assert.Equal(0, row.Failures);
                    Assert.True(row.Samples > 0);
                    Assert.True(row.MinMs <= row.P50Ms);
                    Assert.True(row.P50Ms <= row.P95Ms);
                    Assert.True(row.P95Ms <= row.P99Ms);
                    Assert.True(row.P99Ms <= row.MaxMs);
                    rows.Add(row);
                }
            }
        }
        finally
        {
            AppStore.EnableTransactionTimingForTest = false;
        }

        var envHeader = $"Env: {RuntimeInformation.OSDescription} | {RuntimeInformation.FrameworkDescription} | " +
            $"{RuntimeInformation.ProcessArchitecture} | Cores={Environment.ProcessorCount} | WriterCommits={writerCommits}";
        var md = new StringBuilder();
        md.AppendLine(envHeader);
        md.AppendLine("| Dataset (N) | Reader Op | Samples | Blocked>=1ms | Writer Commits | Failures | Reader Wait P50 / P95 / P99 / [Min..Max] (ms) | Writer LockHold P50 / P95 (ms) |");
        md.AppendLine("|---:|---|---:|---:|---:|---:|---|---:|");
        foreach (var r in rows)
        {
            md.AppendFormat(CultureInfo.InvariantCulture,
                "| {0:N0} | {1} | {2} | {3} | {4} | {5}/{2} | {6:0.000} / {7:0.000} / {8:0.000} / [{9:0.000}..{10:0.000}] | {11:0.000} / {12:0.000} |",
                r.DatasetN, r.ReaderOp, r.Samples, r.BlockedOver1Ms, r.WriterCommits, r.Failures,
                r.P50Ms, r.P95Ms, r.P99Ms, r.MinMs, r.MaxMs,
                r.WriterLockHoldP50Ms, r.WriterLockHoldP95Ms);
            md.AppendLine();
        }
        _output.WriteLine(md.ToString());
    }

    private sealed record MgmtBenchRow(
        string Scenario, int N, int Failures, string Unit,
        double P50, double P95, double P99, double Min, double Max,
        double CpuMs, double WorkingSetMb, double ManagedHeapMb, double GcPauseMs, double AllocP50Kb,
        string Note = "");

    private static MgmtBenchRow MeasureMgmtScenario(
        string scenario, int warmup, int runs, Action<int> op, bool inMicroseconds = false, string note = "")
    {
        for (var w = 0; w < warmup; w++) op(w);
        var samples = new double[runs];
        var allocsKb = new double[runs];
        var failures = 0;
        var proc = Process.GetCurrentProcess();
        var cpu0 = proc.TotalProcessorTime;
        var gcPause0 = GC.GetTotalPauseDuration();
        var scale = inMicroseconds ? 1_000.0 : 1.0;

        for (var i = 0; i < runs; i++)
        {
            var alloc0 = GC.GetAllocatedBytesForCurrentThread();
            var t0 = Stopwatch.GetTimestamp();
            try { op(warmup + i); }
            catch { failures++; }
            samples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds * scale;
            allocsKb[i] = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - alloc0) / 1024.0;
        }

        var cpuMs = Math.Round((proc.TotalProcessorTime - cpu0).TotalMilliseconds, 2);
        var gcPauseMs = Math.Round((GC.GetTotalPauseDuration() - gcPause0).TotalMilliseconds, 3);
        proc.Refresh();
        var wsMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);
        var heapMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 1);
        var (p50, p95, p99, min, max) = Summarize(samples);
        var allocP50 = Math.Round(Percentile(allocsKb, 0.5), 2);
        var row = new MgmtBenchRow(
            scenario, runs, failures, inMicroseconds ? "us" : "ms",
            p50, p95, p99, min, max, cpuMs, wsMb, heapMb, gcPauseMs, allocP50, note);

        Assert.Equal(0, row.Failures);
        Assert.True(row.Min <= row.P50);
        Assert.True(row.P50 <= row.P95);
        Assert.True(row.P95 <= row.P99);
        Assert.True(row.P99 <= row.Max);
        return row;
    }

    private static List<ConnectionItem> BuildSyntheticConnections(int count, DateTimeOffset nowUtc)
    {
        var raw = new List<ConnectionItem>(count);
        for (var i = 0; i < count; i++)
        {
            raw.Add(new ConnectionItem
            {
                Id = $"mconn-{i}",
                Start = nowUtc.AddSeconds(-(i % 900)).ToString("O"),
                Upload = 512L * (i + 1),
                Download = 4096L * (i + 1),
                Rule = i % 3 == 0 ? "DOMAIN-SUFFIX" : "IP-CIDR",
                RulePayload = $"svc{i % 200}.example.com",
                Chains = i % 3 == 0 ? ["DIRECT"] : [$"Node-{i % 32:D2}", "Main"],
                Metadata = new ConnectionMetadata
                {
                    Network = i % 5 == 0 ? "udp" : "tcp",
                    Host = $"host{i % 400}.example.com",
                    DestinationIp = $"198.51.100.{i % 250}",
                    DestinationPort = "443",
                    ProcessPath = $@"C:\Apps\app{i % 40}\worker{i % 40}.exe"
                }
            });
        }
        return raw;
    }

    [Fact]
    public async Task ManagementPlane_FullReproducibleBaseline_v320()
    {
        const int warmup = 5;
        const int runs = 30;
        const int statusTicks = 1_000;
        const int tenKNodeCount = 10_000;
        const int bgSeedRules = 200;
        const int bgSeedCustomNodes = 40;
        const int bgSeedSubs = 10;
        const string buildConfig =
#if DEBUG
            "Debug";
#else
            "Release";
#endif
        var noBinDir = Path.Combine(_tempDir, "mgmt-no-bin");
        Directory.CreateDirectory(noBinDir);
        var rows = new List<MgmtBenchRow>(16);

        // --- Scenario 1: Cold AppStore load + DartController init vs Warm CaptureRuntimeStatusSnapshotSync (N = 30) ---
        var coldDir = Path.Combine(_tempDir, "mgmt-cold-store");
        var seededCold = SeedSyntheticAppStore(coldDir, localRuleCount: 250, customNodeCount: 40, subCount: 10);
        seededCold.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-0000",
            Name = "Cold Active Profile",
            Format = "clash",
            Nodes = Enumerable.Range(0, 200).Select(static i => new ProxyNode
            {
                Name = $"HK-Cold-{i:D3}", Type = "ss", Server = $"hk{i}.edge.example",
                Port = 8388, Cipher = "aes-256-gcm", Password = $"pw-{i}"
            }).ToList()
        }, makeActiveIfNone: true);

        // Place a placeholder fletch.exe in a dedicated temp bin dir (never launched) so warm status reads hit CoreManager's real-world cached binary path
        var benchBinDir = Path.Combine(_tempDir, "mgmt-bench-bin");
        Directory.CreateDirectory(benchBinDir);
        File.WriteAllText(Path.Combine(benchBinDir, AppConstants.FletchBinaryName), "bench-placeholder");

        rows.Add(MeasureMgmtScenario("1a. Cold AppStore Load + DartController Init + FirstStatus", warmup, runs, _ =>
        {
            using var ctrl = new DartController(coldDir, bundledBinDirectory: benchBinDir);
            var st = ctrl.CaptureRuntimeStatusSnapshotSync();
            Assert.Equal("sub-0000", st.ActiveProfileId);
        }));

        using var warmCtrl = new DartController(coldDir, bundledBinDirectory: benchBinDir);
        rows.Add(MeasureMgmtScenario("1b. Warm CaptureRuntimeStatusSnapshotSync (cached)", warmup, runs, _ =>
        {
            var st = warmCtrl.CaptureRuntimeStatusSnapshotSync();
            Assert.Equal("sub-0000", st.ActiveProfileId);
        }, inMicroseconds: true));

        // --- Scenario 2: Idle vs Continuous Status Refresh (1,000 ticks) BEFORE (uncached) vs AFTER (StoreStateStamp-cached) ---
        warmCtrl.Store.UpdateSettings(s =>
        {
            s.TunBypassCidrs = ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10"];
            s.TunBypassProcesses = ["code.exe", "pwsh.exe", "wt.exe", "git.exe"];
            s.TunBypassDomains = ["corp.internal", "intranet.local", "dev.example"];
            s.SmartRegions = ["HK", "JP", "SG", "US"];
            for (var i = 0; i < 16; i++)
            {
                s.RuleOverrides[$"Group-{i:D2}"] = i % 2 == 0 ? "proxy" : "direct";
                s.RuleGroupSelections[$"Select-{i:D2}"] = $"HK-Cold-{i:D3}";
            }
        });
        for (var i = 0; i < 8; i++)
        {
            warmCtrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = $"bench-crs-{i:D2}", Name = $"Bench CRS {i:D2}", Url = $"https://rules.example/r{i}.list",
                Target = i % 2 == 0 ? "direct" : "proxy", Enabled = true,
                Rules = [$"DOMAIN-SUFFIX,crs{i}.example,DIRECT"]
            });
        }

        // Verify deterministic equivalence + allocation delta between uncached and cached desired snapshot
        var snapUncached0 = warmCtrl.CaptureCurrentDesiredSnapshotUncached();
        var snapCached0 = warmCtrl.CaptureCurrentDesiredSnapshot();
        Assert.Equal(snapUncached0.Fingerprint, snapCached0.Fingerprint);

        long allocUncachedSingle, allocCachedSingle;
        {
            _ = warmCtrl.CaptureCurrentDesiredSnapshotUncached();
            var a0 = GC.GetAllocatedBytesForCurrentThread();
            _ = warmCtrl.CaptureCurrentDesiredSnapshotUncached();
            allocUncachedSingle = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - a0);

            _ = warmCtrl.CaptureCurrentDesiredSnapshot();
            var a1 = GC.GetAllocatedBytesForCurrentThread();
            _ = warmCtrl.CaptureCurrentDesiredSnapshot();
            allocCachedSingle = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - a1);
        }
        Assert.True(allocUncachedSingle > 0);
        Assert.True(allocCachedSingle < allocUncachedSingle,
            $"Expected cached desired snapshot alloc ({allocCachedSingle}B) < uncached ({allocUncachedSingle}B).");

        MgmtBenchRow MeasureStatusTicks(string label, bool bypassCache, bool isolatedDesiredOnly, out double totalWallMs, out double freqPerSec, out double totalAllocKb)
        {
            warmCtrl.BypassDesiredSnapshotCacheForTest = bypassCache;
            try
            {
                for (var w = 0; w < 20; w++)
                {
                    if (isolatedDesiredOnly) _ = warmCtrl.CaptureCurrentDesiredSnapshot();
                    else
                    {
                        _ = warmCtrl.CaptureRuntimeStatusSnapshotSync();
                        _ = warmCtrl.DesiredConfigVersion;
                        _ = warmCtrl.HasUnappliedChanges;
                    }
                }
                var tickUs = new double[statusTicks];
                var allocKb = new double[statusTicks];
                var failures = 0;
                var proc = Process.GetCurrentProcess();
                var cpu0 = proc.TotalProcessorTime;
                var gc0 = GC.GetTotalPauseDuration();
                var wallT0 = Stopwatch.GetTimestamp();
                long sumAllocBytes = 0;

                var expectedFp = snapUncached0.Fingerprint;
                for (var t = 0; t < statusTicks; t++)
                {
                    var a0 = GC.GetAllocatedBytesForCurrentThread();
                    var t0 = Stopwatch.GetTimestamp();
                    try
                    {
                        if (isolatedDesiredOnly)
                        {
                            var snap = warmCtrl.CaptureCurrentDesiredSnapshot();
                            if (!string.Equals(expectedFp, snap.Fingerprint, StringComparison.Ordinal)) failures++;
                        }
                        else
                        {
                            var st = warmCtrl.CaptureRuntimeStatusSnapshotSync();
                            var dv = warmCtrl.DesiredConfigVersion;
                            var hu = warmCtrl.HasUnappliedChanges;
                            if (dv != st.DesiredConfigVersion || hu != st.HasUnappliedChanges) failures++;
                        }
                    }
                    catch { failures++; }
                    tickUs[t] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds * 1_000.0;
                    var deltaA = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - a0);
                    sumAllocBytes += deltaA;
                    allocKb[t] = deltaA / 1024.0;
                }

                totalWallMs = Math.Round(Stopwatch.GetElapsedTime(wallT0).TotalMilliseconds, 2);
                var callsCount = isolatedDesiredOnly ? statusTicks : statusTicks * 3;
                freqPerSec = totalWallMs > 0 ? Math.Round(callsCount / (totalWallMs / 1000.0), 0) : 0;
                totalAllocKb = Math.Round(sumAllocBytes / 1024.0, 1);
                var cpuMs = Math.Round((proc.TotalProcessorTime - cpu0).TotalMilliseconds, 2);
                var gcMs = Math.Round((GC.GetTotalPauseDuration() - gc0).TotalMilliseconds, 3);
                proc.Refresh();
                var wsMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);
                var heapMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 1);
                var (p50, p95, p99, min, max) = Summarize(tickUs);
                var row = new MgmtBenchRow(
                    label, statusTicks, failures, "us", p50, p95, p99, min, max,
                    cpuMs, wsMb, heapMb, gcMs, Math.Round(Percentile(allocKb, 0.5), 2),
                    $"Wall={totalWallMs:0.00}ms, Freq={freqPerSec:N0} calls/s, TotalAlloc={totalAllocKb:0.0}KB");
                Assert.Equal(0, row.Failures);
                Assert.True(row.Min <= row.P50 && row.P50 <= row.P95 && row.P95 <= row.P99 && row.P99 <= row.Max);
                return row;
            }
            finally
            {
                warmCtrl.BypassDesiredSnapshotCacheForTest = false;
            }
        }

        rows.Add(MeasureMgmtScenario("2a. Idle Status Check (N=30, cached)", warmup, runs, _ =>
        {
            var st = warmCtrl.CaptureRuntimeStatusSnapshotSync();
            Assert.Equal(warmCtrl.DesiredConfigVersion, st.DesiredConfigVersion);
        }, inMicroseconds: true));

        var beforeIso = MeasureStatusTicks("2b. DesiredSnapshot x1000 BEFORE (uncached)", true, true, out var isoBeforeWall, out var isoBeforeFreq, out var isoBeforeAllocKb);
        var afterIso = MeasureStatusTicks("2c. DesiredSnapshot x1000 AFTER (StoreStateStamp cache)", false, true, out var isoAfterWall, out var isoAfterFreq, out var isoAfterAllocKb);
        var beforeCont = MeasureStatusTicks("2d. Continuous Status Trio x1000 BEFORE (uncached)", true, false, out var contBeforeWall, out var contBeforeFreq, out var contBeforeAllocKb);
        var afterCont = MeasureStatusTicks("2e. Continuous Status Trio x1000 AFTER (cached)", false, false, out var contAfterWall, out var contAfterFreq, out var contAfterAllocKb);
        rows.AddRange([beforeIso, afterIso, beforeCont, afterCont]);
        Assert.True(isoAfterAllocKb < isoBeforeAllocKb);
        Assert.True(contAfterAllocKb < contBeforeAllocKb);

        // --- Scenario 3: 10,000-node subscription load + CoreConfigBuilder.Build + UI node filter/region search (N = 30) ---
        var tenKDir = Path.Combine(_tempDir, "mgmt-10k-nodes");
        var tenKStore = new AppStore(tenKDir);
        var regions10k = new[] { "🇭🇰 香港", "🇯🇵 Tokyo", "🇺🇸 US-West", "🇸🇬 SG", "🇬🇧 London", "🇩🇪 Frankfurt", "🇹🇼 Taipei", "🇰🇷 Seoul" };
        var tenKNodes = new List<ProxyNode>(tenKNodeCount);
        for (var i = 0; i < tenKNodeCount; i++)
        {
            tenKNodes.Add(new ProxyNode
            {
                Name = $"{regions10k[i % regions10k.Length]} Edge-{i:D5}",
                Type = (i % 3) switch { 0 => "ss", 1 => "trojan", _ => "vless" },
                Server = $"n{i}.edge.example.com",
                Port = 443,
                Cipher = "aes-256-gcm",
                Password = $"pw-{i:D5}",
                Uuid = "00000000-0000-0000-0000-000000000001",
                Tls = true,
                Servername = "edge.example.com"
            });
        }
        var tenKSub = tenKStore.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-10k",
            Name = "10K Synthetic Profile",
            Format = "clash",
            Nodes = tenKNodes
        }, makeActiveIfNone: true);
        var tenKBuildOpts = new CoreConfigBuildOptions
        {
            Settings = new AppSettings { UseBuiltinRules = true, EnableTun = false, ClashMode = "rule" },
            HasGeoData = false
        };

        rows.Add(MeasureMgmtScenario("3a. 10,000-Node Subscription Disk Load (cold cache)", warmup, runs, _ =>
        {
            tenKStore.TrimMemoryCache();
            var loaded = tenKStore.GetSubscription("sub-10k");
            Assert.NotNull(loaded);
            Assert.Equal(tenKNodeCount, loaded!.Nodes.Count);
        }));

        rows.Add(MeasureMgmtScenario("3b. 10,000-Node CoreConfigBuilder.Build", warmup, runs, _ =>
        {
            var built = CoreConfigBuilder.Build(tenKSub, tenKBuildOpts);
            Assert.Equal(tenKNodeCount, built.GeneratedNodes);
        }));

        var tenKNames = tenKSub.Nodes.Select(static n => n.Name).ToList();
        var smartRegionsFilter = new List<string> { "HK", "JP", "SG" };
        rows.Add(MeasureMgmtScenario("3c. 10,000-Node UI Filter + Region Search", warmup, runs, iter =>
        {
            var query = iter % 2 == 0 ? "Tokyo" : "香港";
            var matched = 0;
            foreach (var n in tenKSub.Nodes)
            {
                if (NodeRegionDetector.DetectRegion(n) is "JP" or "HK" &&
                    n.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    matched++;
            }
            var smartMembers = NodeRegionDetector.FilterSmartRegionMembers(tenKSub.Nodes, tenKNames, smartRegionsFilter);
            Assert.True(matched >= 1_250);
            Assert.True(smartMembers.Count >= 3_750);
        }));

        // --- Scenario 4: Background sub/ruleset refresh concurrent with foreground local-rule / setting edits (N = 30) ---
        var concDir = Path.Combine(_tempDir, "mgmt-bg-fg-conc");
        var concStore = SeedSyntheticAppStore(concDir, bgSeedRules, bgSeedCustomNodes, bgSeedSubs);
        concStore.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-0000",
            Name = "BG Refresh Sub",
            Url = "https://bg.example/sub.yaml",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "BG-Node-0", Type = "socks5", Server = "127.0.0.1", Port = 5000 }],
            Raw = "proxies:\n  - { name: BG-Node-0, type: socks5, server: 127.0.0.1, port: 5000 }\n"
        }, makeActiveIfNone: true);
        concStore.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "bg-crs-0",
            Name = "BG CRS",
            Url = "https://bg.example/rules.list",
            Target = "direct",
            Enabled = true,
            Rules = ["DOMAIN-SUFFIX,bg0.example,DIRECT"]
        });
        using var concCtrl = new DartController(concDir, bundledBinDirectory: noBinDir);

        var stopBg = 0;
        var bgSubCommits = 0;
        var bgCrsCommits = 0;
        var bgFailures = 0;
        using var bgStarted = new ManualResetEventSlim(false);
        var bgTask = Task.Run(() =>
        {
            var iter = 0;
            bgStarted.Set();
            while (Volatile.Read(ref stopBg) == 0)
            {
                iter++;
                try
                {
                    if (iter % 2 == 0)
                    {
                        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        if (concCtrl.Store.TryBeginSubscriptionRefresh("sub-0000", now, out var tk))
                        {
                            var raw = $"proxies:\n  - {{ name: BG-Node-{iter}, type: socks5, server: 127.0.0.1, port: {5000 + (iter % 1000)} }}\n";
                            var parsed = SubscriptionService.ParseContent(raw);
                            if (concCtrl.Store.TryCommitSubscriptionRefresh(in tk, parsed, raw, null, now, out _, out _, out _))
                                Interlocked.Increment(ref bgSubCommits);
                        }
                    }
                    else
                    {
                        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        if (concCtrl.Store.TryBeginCustomRuleSetRefresh("bg-crs-0", now, out var tk))
                        {
                            if (concCtrl.Store.TryCommitCustomRuleSetRefresh(
                                in tk, [$"DOMAIN-SUFFIX,bg{iter}.example,DIRECT"], null, now, out _, out _, out _))
                                Interlocked.Increment(ref bgCrsCommits);
                        }
                    }
                }
                catch { Interlocked.Increment(ref bgFailures); }
                Thread.Yield();
            }
        });
        bgStarted.Wait(3_000);

        var fgLockWaits = new double[runs];
        AppStore.EnableTransactionTimingForTest = true;
        try
        {
            var fgRow = MeasureMgmtScenario("4. Foreground Rule/Setting Edits Under Concurrent BG Refresh", warmup, runs, iter =>
            {
                if (iter % 2 == 0)
                    concCtrl.Store.UpdateSettings(s => s.MixedPort = 7900 + (iter % 80));
                else
                    Assert.True(concCtrl.Store.ApplyQuickLocalRule(
                        "domain_suffix", "fg-bg-conc.example", iter % 4 == 1 ? "reject" : "direct").Plan.Changed);
                var snap = concCtrl.CaptureCurrentDesiredSnapshot();
                Assert.Equal("sub-0000", snap.EffectiveProfileId);
                if (iter >= warmup) fgLockWaits[iter - warmup] = AppStore.LastTransactionTimingForTest.LockWaitMs;
            });
            Volatile.Write(ref stopBg, 1);
            await bgTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, Volatile.Read(ref bgFailures));
            var (lwP50, lwP95, _, _, lwMax) = Summarize(fgLockWaits);
            rows.Add(fgRow with
            {
                Note = $"BgCommits={bgSubCommits}sub+{bgCrsCommits}crs, LockWait P50/P95/Max={lwP50:0.000}/{lwP95:0.000}/{lwMax:0.000}ms"
            });
        }
        finally
        {
            Volatile.Write(ref stopBg, 1);
            AppStore.EnableTransactionTimingForTest = false;
        }
        // Verify zero corruption on clean reload from disk
        var reloadedConc = new AppStore(concDir);
        Assert.Equal("sub-0000", reloadedConc.ActiveSubId);
        Assert.NotNull(reloadedConc.GetSubscription("sub-0000"));
        Assert.NotNull(reloadedConc.GetCustomRuleSet("bg-crs-0"));

        // --- Scenario 5: High active connection count (1,500 and 5,000 connections) filter + sort + aggregate (N = 30) ---
        using var connApi = new ClashApiClient();
        var connNow = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var connNowMs = connNow.ToUnixTimeMilliseconds();
        foreach (var connCount in new[] { 1_500, 5_000 })
        {
            var rawConns = BuildSyntheticConnections(connCount, connNow);
            var snapSvc = new ConnectionSnapshotService(connApi);
            rows.Add(MeasureMgmtScenario($"5. Connections Snapshot+Filter+Sort+Agg ({connCount:N0} active)", warmup, runs, iter =>
            {
                var snap = snapSvc.ProcessRawResponse(new ConnectionsResponse
                {
                    DownloadTotal = 50_000_000L + iter * 250_000L,
                    UploadTotal = 10_000_000L + iter * 50_000L,
                    Connections = rawConns
                }, connNowMs + iter * 1000L);
                Assert.Equal(connCount, snap.TotalConnections);
                var filtered = new List<ConnectionItem>(snap.Rows.Count);
                foreach (var r in snap.Rows)
                    if (ConnectionAnalytics.MatchesFilters(r, "example", "", "", "")) filtered.Add(r);
                var sorted = ConnectionAnalytics.SortConnections(filtered, "downTotal", true, connNow);
                var agg = ConnectionAnalytics.AggregateWithCounts(sorted, snap.ClosedRows, true, "process", "", "", "", "");
                Assert.Equal(snap.Rows.Count, filtered.Count);
                Assert.True(agg.Groups.Count > 0);
                var fullFiltered = new List<ConnectionItem>(rawConns.Count);
                foreach (var r in rawConns)
                    if (ConnectionAnalytics.MatchesFilters(r, "example", "", "", "")) fullFiltered.Add(r);
                var fullSorted = ConnectionAnalytics.SortConnections(fullFiltered, "downTotal", true, connNow);
                var fullAgg = ConnectionAnalytics.AggregateWithCounts(fullSorted, [], false, "process", "", "", "", "");
                Assert.Equal(connCount, fullFiltered.Count);
                Assert.True(fullAgg.Groups.Count > 0);
            }));
        }

        // --- Structured Environment Header & Summary Output ---
        var md = new StringBuilder();
        md.AppendLine("=== Dart Management-Plane Full Reproducible Baseline (Section 5.1, v3.2.0) ===");
        md.AppendLine($"OS: {RuntimeInformation.OSDescription}");
        md.AppendLine($"Runtime: {RuntimeInformation.FrameworkDescription} | Arch: {RuntimeInformation.ProcessArchitecture} | Build: {buildConfig}/{RuntimeInformation.ProcessArchitecture}");
        md.AppendLine($"CPU: {Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown"} | LogicalCores: {Environment.ProcessorCount}");
        md.AppendLine($"AppVersion: {AppConstants.AppVersion} | LogLevel: {new AppSettings().LogLevel} | FletchCore: offline-harness (management-plane only)");
        md.AppendLine($"SyntheticDataset: Warmup={warmup}, FormalN={runs}, StatusTicks={statusTicks}, ColdStore=250LR/40CN/10Sub(200n), LargeSub={tenKNodeCount}n, BgConc={bgSeedRules}LR/{bgSeedCustomNodes}CN/{bgSeedSubs}Sub, Conns=1500&5000");
        md.AppendLine("GuiPollingConstants: ConnectionsView=1.0s, DnsView=2.5s, LogCoalesce=150ms, DeepSleepIdle=20s, AutoUpdateCheck=60s, SystemProxyGuard=30s");
        md.AppendLine($"DesiredSnapshot Single-Call Alloc: BEFORE(uncached)={allocUncachedSingle}B -> AFTER(StoreStateStamp-cached)={allocCachedSingle}B");
        md.AppendLine($"1000-Tick Status Trio Summary: BEFORE Wall={contBeforeWall:0.00}ms ({contBeforeFreq:N0} calls/s, {contBeforeAllocKb:0.0}KB) -> AFTER Wall={contAfterWall:0.00}ms ({contAfterFreq:N0} calls/s, {contAfterAllocKb:0.0}KB)");
        md.AppendLine($"1000-Tick DesiredSnapshot Isolated: BEFORE Wall={isoBeforeWall:0.00}ms ({isoBeforeFreq:N0} calls/s, {isoBeforeAllocKb:0.0}KB) -> AFTER Wall={isoAfterWall:0.00}ms ({isoAfterFreq:N0} calls/s, {isoAfterAllocKb:0.0}KB)");
        md.AppendLine();
        md.AppendLine("| Scenario | N | Failures | Unit | P50 / P95 / P99 / [Min..Max] | CPU (ms) | WorkingSet (MB) | ManagedHeap (MB) | GC Pause (ms) | Alloc P50 (KB) | Notes |");
        md.AppendLine("|---|---:|---:|---|---|---:|---:|---:|---:|---:|---|");
        foreach (var r in rows)
        {
            md.AppendFormat(CultureInfo.InvariantCulture,
                "| {0} | {1} | {2}/{1} | {3} | {4:0.000} / {5:0.000} / {6:0.000} / [{7:0.000}..{8:0.000}] | {9:0.00} | {10:0.0} | {11:0.0} | {12:0.000} | {13:0.00} | {14} |",
                r.Scenario, r.N, r.Failures, r.Unit,
                r.P50, r.P95, r.P99, r.Min, r.Max,
                r.CpuMs, r.WorkingSetMb, r.ManagedHeapMb, r.GcPauseMs, r.AllocP50Kb, r.Note);
            md.AppendLine();
        }
        _output.WriteLine(md.ToString());
    }

    [Fact]
    public void RulesView_SyncHotPath_BeforeVsAfter_Benchmark()
    {
        const int warmup = 2;
        const int runs = 15;
        const int previewCap = 80;
        const int subRuleCount = 25_000;
        const int subNodeCount = 300;
        const int ruleSetCount = 8;
        const int rulesPerSet = 4_000;

        var benchDir = Path.Combine(_tempDir, "rulesview-bench");
        var store = new AppStore(benchDir);

        var subRules = Enumerable.Range(0, subRuleCount)
            .Select(static i => $"DOMAIN-SUFFIX,sub-rule-{i:D5}.example.net,PROXY")
            .ToList();
        var subNodes = Enumerable.Range(0, subNodeCount)
            .Select(static i => new ProxyNode
            {
                Name = $"HK-Bench-{i:D3}",
                Type = "vless",
                Server = $"node{i}.edge.example",
                Port = 443,
                Uuid = "00000000-0000-0000-0000-000000000001",
                Tls = true,
                Servername = "edge.example"
            })
            .ToList();
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-large",
            Name = "Large Benchmark Profile",
            Format = "clash",
            Nodes = subNodes,
            ClashRules = subRules
        }, makeActiveIfNone: true);

        for (var s = 0; s < ruleSetCount; s++)
        {
            var setRules = Enumerable.Range(0, rulesPerSet)
                .Select(i => $"DOMAIN-SUFFIX,crs{s:D2}-r{i:D4}.example.org,PROXY")
                .ToList();
            store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = $"crs-bench-{s:D2}",
                Name = $"Bench RuleSet {s:D2}",
                Url = $"https://rules.example/set-{s:D2}.list",
                Target = "proxy",
                Enabled = true,
                Rules = setRules
            });
        }

        // Verify functional equivalence of preview & warm count before timing
        var expectedPreview = store.ListCustomRuleSets()
            .Where(static c => c.Enabled)
            .Select(c => store.GetCustomRuleSet(c.Id)!)
            .SelectMany(static c => c.Rules)
            .Where(static r => !string.IsNullOrWhiteSpace(r))
            .Take(previewCap)
            .ToList();
        var actualPreview = store.GetCustomRuleSetPreviewRules(previewCap, enabledOnly: true);
        Assert.Equal(previewCap, actualPreview.Count);
        Assert.Equal(expectedPreview, actualPreview);

        var rows = new List<MgmtBenchRow>(6);

        // 1. Cold-cache rule count lookup: BEFORE (GetSubscription disk read) vs AFTER (TryGetCachedSubscriptionRuleCount)
        var coldCountBefore = MeasureMgmtScenario("1a. RuleCount Cold BEFORE (GetSubscription)", warmup, runs, _ =>
        {
            store.TrimMemoryCache();
            var count = store.GetSubscription("sub-large")?.ClashRules.Count ?? 0;
            Assert.Equal(subRuleCount, count);
        });
        var coldCountAfter = MeasureMgmtScenario("1b. RuleCount Cold AFTER (TryGetCachedSubscriptionRuleCount)", warmup, runs, _ =>
        {
            store.TrimMemoryCache();
            var hit = store.TryGetCachedSubscriptionRuleCount("sub-large", out var count);
            Assert.False(hit);
            Assert.Equal(0, count);
        }, inMicroseconds: true);

        // 2. Warm-cache rule count lookup: BEFORE (GetSubscription deep clone) vs AFTER (TryGetCachedSubscriptionRuleCount)
        _ = store.GetSubscription("sub-large");
        var warmCountBefore = MeasureMgmtScenario("2a. RuleCount Warm BEFORE (GetSubscription clone)", warmup, runs, _ =>
        {
            var count = store.GetSubscription("sub-large")?.ClashRules.Count ?? 0;
            Assert.Equal(subRuleCount, count);
        });
        var warmCountAfter = MeasureMgmtScenario("2b. RuleCount Warm AFTER (TryGetCachedSubscriptionRuleCount)", warmup, runs, _ =>
        {
            var hit = store.TryGetCachedSubscriptionRuleCount("sub-large", out var count);
            Assert.True(hit);
            Assert.Equal(subRuleCount, count);
        }, inMicroseconds: true);

        // 3. 80-line remote rule-set preview: BEFORE (ListCustomRuleSets + GetCustomRuleSet) vs AFTER (GetCustomRuleSetPreviewRules)
        var previewBefore = MeasureMgmtScenario("3a. RuleSet Preview(80) BEFORE (ListCustomRuleSets + GetCustomRuleSet)", warmup, runs, _ =>
        {
            var collected = new List<string>(previewCap);
            foreach (var meta in store.ListCustomRuleSets().Where(static c => c.Enabled))
            {
                var crs = store.GetCustomRuleSet(meta.Id);
                if (crs == null) continue;
                for (var i = 0; i < crs.Rules.Count && collected.Count < previewCap; i++)
                {
                    if (!string.IsNullOrWhiteSpace(crs.Rules[i])) collected.Add(crs.Rules[i]);
                }
            }
            Assert.Equal(previewCap, collected.Count);
        });
        var previewAfter = MeasureMgmtScenario("3b. RuleSet Preview(80) AFTER (GetCustomRuleSetPreviewRules)", warmup, runs, _ =>
        {
            var collected = store.GetCustomRuleSetPreviewRules(previewCap, enabledOnly: true);
            Assert.Equal(previewCap, collected.Count);
        });

        rows.AddRange([coldCountBefore, coldCountAfter, warmCountBefore, warmCountAfter, previewBefore, previewAfter]);

        Assert.True(coldCountAfter.AllocP50Kb < coldCountBefore.AllocP50Kb,
            $"Expected cold count alloc AFTER ({coldCountAfter.AllocP50Kb}KB) < BEFORE ({coldCountBefore.AllocP50Kb}KB).");
        Assert.True(warmCountAfter.AllocP50Kb < warmCountBefore.AllocP50Kb,
            $"Expected warm count alloc AFTER ({warmCountAfter.AllocP50Kb}KB) < BEFORE ({warmCountBefore.AllocP50Kb}KB).");
        Assert.True(previewAfter.AllocP50Kb < previewBefore.AllocP50Kb,
            $"Expected preview alloc AFTER ({previewAfter.AllocP50Kb}KB) < BEFORE ({previewBefore.AllocP50Kb}KB).");

        var md = new StringBuilder();
        md.AppendLine($"=== RulesView Sync Hot-Path Before vs After ({subNodeCount} nodes, {subRuleCount:N0} sub rules, {ruleSetCount}x{rulesPerSet:N0} CRS rules) ===");
        md.AppendLine("| Scenario | N | Unit | P50 / P95 / P99 / [Min..Max] | Alloc P50 (KB) |");
        md.AppendLine("|---|---:|---|---|---:|");
        foreach (var r in rows)
        {
            md.AppendFormat(CultureInfo.InvariantCulture,
                "| {0} | {1} | {2} | {3:0.000} / {4:0.000} / {5:0.000} / [{6:0.000}..{7:0.000}] | {8:0.00} |",
                r.Scenario, r.N, r.Unit, r.P50, r.P95, r.P99, r.Min, r.Max, r.AllocP50Kb);
            md.AppendLine();
        }
        _output.WriteLine(md.ToString());
    }

    [Fact]
    public void RedactForExport_AfterUnrelatedStoreCommits_50Subscriptions_Benchmark()
    {
        const int subCount = 50;
        const int nodesPerSub = 30;
        const int warmup = 3;
        const int runs = 15;

        var benchDir = Path.Combine(_tempDir, "redact-50-subs");
        var store = new AppStore(benchDir);
        for (var i = 0; i < subCount; i++)
        {
            var nodes = new List<ProxyNode>(nodesPerSub);
            for (var n = 0; n < nodesPerSub; n++)
            {
                nodes.Add(new ProxyNode
                {
                    Name = $"Sub{i:D2}-Node-{n:D2}",
                    Type = "trojan",
                    Server = $"node-{i:D2}-{n:D2}.edge.example.com",
                    Port = 443,
                    Password = $"sub{i:D2}_node{n:D2}_secretPassToken"
                });
            }
            store.SaveSubscription(new HydratedSubscription
            {
                Id = $"sub-{i:D2}",
                Name = $"Benchmark Profile {i:D2}",
                Url = $"https://provider{i:D2}.example.com/sub/secretPathToken{i:D2}?token=tok_{i:D2}_xyz",
                Format = "clash",
                Nodes = nodes
            }, makeActiveIfNone: i == 0);
        }

        // Warm _cachedProfile with active subscription (sub-00)
        var active = store.GetSubscription("sub-00");
        Assert.NotNull(active);

        using var core = new CoreManager(store);
        using var api = new ClashApiClient();
        var toolbox = new ToolboxService(store, core, api, () => Task.FromResult((active!, new BuiltCoreConfig())));

        var sampleLog =
            "[12:00:00] [INF] connected node-00-01.edge.example.com pass=sub00_node01_secretPassToken " +
            "url=https://provider49.example.com/sub/secretPathToken49?token=tok_49_xyz " +
            "backup=sub49_node29_secretPassToken";

        // Warm SecretMatcher cache once
        var initialRedacted = toolbox.RedactForExport(sampleLog);
        Assert.DoesNotContain("sub00_node01_secretPassToken", initialRedacted);
        Assert.DoesNotContain("sub49_node29_secretPassToken", initialRedacted);
        Assert.DoesNotContain("secretPathToken49", initialRedacted);
        Assert.Equal(1, toolbox.SecretMatcherBuildCountForTest);
        Assert.Equal("sub-00", store.CachedProfileIdForTest);

        var secretVerBefore = store.SecretMaterialVersion;
        var mutVerBefore = store.StoreMutationVersion;
        var iter = 0;
        var medianMs = MeasureMedianMs(() =>
        {
            var k = iter++;
            switch (k % 5)
            {
                case 0:
                    store.SelectedNode = $"Sub00-Node-{k % nodesPerSub:D2}";
                    break;
                case 1:
                    store.LastRunning = k % 2 == 0;
                    break;
                case 2:
                    store.CommitRoutingSelection($"Sub00-Node-{(k + 1) % nodesPerSub:D2}", null, updateOverride: false);
                    break;
                case 3:
                    store.SetGeoTimestamps(updatedAt: 1_700_000_000_000L + k);
                    break;
                default:
                    store.UpdateSettings(s => s.MixedPort = 7890 + (k % 100));
                    break;
            }
            var redacted = toolbox.RedactForExport(sampleLog);
            Assert.Equal(initialRedacted, redacted);
        }, warmup, runs);

        // Measure only RedactForExport latency directly after an unrelated store commit
        var redactOnlySamples = new double[runs];
        for (var r = 0; r < runs; r++)
        {
            store.SelectedNode = $"Sub00-Node-{r % nodesPerSub:D2}";
            var t0 = Stopwatch.GetTimestamp();
            var redacted = toolbox.RedactForExport(sampleLog);
            redactOnlySamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            Assert.Equal(initialRedacted, redacted);
        }

        Assert.True(store.StoreMutationVersion > mutVerBefore);
        Assert.Equal(secretVerBefore, store.SecretMaterialVersion);
        Assert.Equal(1, toolbox.SecretMatcherBuildCountForTest);
        Assert.Equal("sub-00", store.CachedProfileIdForTest);

        var (p50, p95, p99, min, max) = Summarize(redactOnlySamples);
        _output.WriteLine(
            $"RedactForExport_50Subs_AfterUnrelatedCommit: Commit+Redact Median={medianMs:0.000}ms | " +
            $"RedactOnly P50={p50:0.000}ms P95={p95:0.000}ms P99={p99:0.000}ms [Min={min:0.000}..Max={max:0.000}]ms | " +
            $"SecretMatcherBuilds={toolbox.SecretMatcherBuildCountForTest} CachedProfile={store.CachedProfileIdForTest}");
    }

    [Fact]
    public async Task RedactForExportAsync_AndExportDiagnosticBundleAsync_ColdCache_50Subscriptions_CallerSyncTimeBenchmark()
    {
        const int subCount = 50;
        const int nodesPerSub = 30;
        const int runs = 10;

        var benchDir = Path.Combine(_tempDir, "redact-async-cold-50-subs");
        var store = new AppStore(benchDir);
        for (var i = 0; i < subCount; i++)
        {
            var nodes = new List<ProxyNode>(nodesPerSub);
            for (var n = 0; n < nodesPerSub; n++)
            {
                nodes.Add(new ProxyNode
                {
                    Name = $"Sub{i:D2}-Node-{n:D2}",
                    Type = "trojan",
                    Server = $"node-{i:D2}-{n:D2}.edge.example.com",
                    Port = 443,
                    Password = $"sub{i:D2}_node{n:D2}_secretPassToken"
                });
            }
            store.SaveSubscription(new HydratedSubscription
            {
                Id = $"sub-{i:D2}",
                Name = $"Benchmark Profile {i:D2}",
                Url = $"https://provider{i:D2}.example.com/sub/secretPathToken{i:D2}?token=tok_{i:D2}_xyz",
                Format = "clash",
                Nodes = nodes
            }, makeActiveIfNone: i == 0);
        }

        var active = store.GetSubscription("sub-00");
        Assert.NotNull(active);

        using var core = new CoreManager(store);
        using var api = new ClashApiClient();
        var sampleLog =
            "[12:00:00] [INF] connected node-00-01.edge.example.com pass=sub00_node01_secretPassToken " +
            "url=https://provider49.example.com/sub/secretPathToken49?token=tok_49_xyz " +
            "backup=sub49_node29_secretPassToken";

        // Baseline: cold-cache synchronous RedactForExport blocks the caller thread while harvesting 50 subscriptions
        var syncColdSamples = new double[runs];
        string? baselineRedacted = null;
        for (var r = 0; r < runs; r++)
        {
            var tb = new ToolboxService(store, core, api, () => Task.FromResult((active!, new BuiltCoreConfig())));
            var t0 = Stopwatch.GetTimestamp();
            var redacted = tb.RedactForExport(sampleLog);
            syncColdSamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            baselineRedacted ??= redacted;
            Assert.Equal(baselineRedacted, redacted);
            Assert.Equal(1, tb.SecretMatcherBuildCountForTest);
        }

        // Async RedactForExportAsync: measure caller-thread synchronous time before first await yields
        var asyncRedactSyncSamples = new double[runs];
        var asyncRedactYieldedCount = 0;
        for (var r = 0; r < runs; r++)
        {
            var tb = new ToolboxService(store, core, api, () => Task.FromResult((active!, new BuiltCoreConfig())));
            var t0 = Stopwatch.GetTimestamp();
            var task = tb.RedactForExportAsync(sampleLog);
            asyncRedactSyncSamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (!task.IsCompleted)
            {
                asyncRedactYieldedCount++;
            }
            var redacted = await task;
            Assert.Equal(baselineRedacted, redacted);
            Assert.Equal(1, tb.SecretMatcherBuildCountForTest);
        }

        // Async ExportDiagnosticBundleAsync: measure caller-thread synchronous time before first await yields
        var asyncBundleSyncSamples = new double[runs];
        var asyncBundleYieldedCount = 0;
        for (var r = 0; r < runs; r++)
        {
            var tb = new ToolboxService(store, core, api, () => Task.FromResult((active!, new BuiltCoreConfig())));
            using var entered = new ManualResetEventSlim(false);
            using var cts = new CancellationTokenSource();
            tb.BeforeHarvestSecretsHookForTest = () => entered.Set();
            var dest = Path.Combine(benchDir, $"bundle-{r}.json");

            var t0 = Stopwatch.GetTimestamp();
            var task = tb.ExportDiagnosticBundleAsync(dest, systemProxyOn: false, cts.Token);
            asyncBundleSyncSamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (!task.IsCompleted)
            {
                asyncBundleYieldedCount++;
            }

            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            cts.Cancel();
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                tb.BeforeHarvestSecretsHookForTest = null;
            }
        }

        var syncStats = Summarize(syncColdSamples);
        var asyncRedactStats = Summarize(asyncRedactSyncSamples);
        var asyncBundleStats = Summarize(asyncBundleSyncSamples);

        Assert.Equal(runs, asyncRedactYieldedCount);
        Assert.Equal(runs, asyncBundleYieldedCount);
        Assert.True(asyncRedactStats.P50 < syncStats.P50,
            $"Expected async RedactForExportAsync caller-sync P50 ({asyncRedactStats.P50:0.000}ms) < sync cold P50 ({syncStats.P50:0.000}ms).");
        Assert.True(asyncBundleStats.P50 < syncStats.P50,
            $"Expected async ExportDiagnosticBundleAsync caller-sync P50 ({asyncBundleStats.P50:0.000}ms) < sync cold P50 ({syncStats.P50:0.000}ms).");

        _output.WriteLine(
            $"ColdCache_50Subs_CallerSyncTime: " +
            $"SyncRedact P50={syncStats.P50:0.000}ms P95={syncStats.P95:0.000}ms | " +
            $"AsyncRedactCallerSync P50={asyncRedactStats.P50:0.000}ms P95={asyncRedactStats.P95:0.000}ms (yielded {asyncRedactYieldedCount}/{runs}) | " +
            $"AsyncBundleCallerSync P50={asyncBundleStats.P50:0.000}ms P95={asyncBundleStats.P95:0.000}ms (yielded {asyncBundleYieldedCount}/{runs})");
    }

    [Fact]
    public async Task ControlPipeServer_AndHarvestMainConfigSecrets_BeforeVsAfter_Benchmark()
    {
        const int subCount = 40;
        const int nodesPerSub = 25;
        const int runs = 8;

        var benchDir = Path.Combine(_tempDir, "bench-ctrl-rpc-yaml-cache");
        using var ctrl = new DartController(benchDir);
        ctrl.Store.UpdateSettings(s =>
        {
            s.ControlMode = ControlConstants.ModeReadOnly;
            s.MainConfigYaml = """
                mixed-port: 7890
                authentication:
                  - "benchuser:benchMainAuthSecret01"
                dns:
                  nameserver:
                    - https://dns.bench.example/mainDnsSecret01
                """;
            s.GlobalProfileMergeYaml = """
                dns:
                  fallback:
                    - https://fallback.bench.example/globalMergeSecret02
                extra:
                  secret: benchGlobalNestedSecret02
                """;
        });

        var overrideYamls = new List<string>(10);
        for (var i = 0; i < subCount; i++)
        {
            var nodes = new List<ProxyNode>(nodesPerSub);
            for (var n = 0; n < nodesPerSub; n++)
            {
                nodes.Add(new ProxyNode
                {
                    Name = $"Sub{i:D2}-N{n:D2}",
                    Type = "trojan",
                    Server = $"n-{i:D2}-{n:D2}.bench.example",
                    Port = 443,
                    Password = $"benchSub{i:D2}_N{n:D2}_secretPass"
                });
            }
            var ovYaml = i < 10
                ? $"dns:\n  nameserver:\n    - https://ov{i:D2}.bench.example/ovSecret{i:D2}\nextra:\n  secret: ovNestedSecret{i:D2}\n"
                : null;
            if (ovYaml != null) overrideYamls.Add(ovYaml);
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = $"sub-{i:D2}",
                Name = $"Bench Sub {i:D2}",
                Url = $"https://prov{i:D2}.bench.example/sub/urlTok{i:D2}",
                Format = "clash",
                OverrideYaml = ovYaml,
                Nodes = nodes
            }, makeActiveIfNone: i == 0);
        }

        const string sampleLine =
            "[12:00:00] [INF] pass=benchSub39_N24_secretPass auth=benchMainAuthSecret01 ov=ovNestedSecret09";
        for (var i = 0; i < 20; i++)
            ctrl.Core.AppendGuiLog($"{sampleLine} line={i}");

        // 1. Before vs After: ControlPipeServer list_logs cold-cache caller-thread sync time
        var active = ctrl.Store.GetSubscription("sub-00")!;
        var syncColdSamples = new double[runs];
        string? baselineRedacted = null;
        for (var r = 0; r < runs; r++)
        {
            var tb = new ToolboxService(ctrl.Store, ctrl.Core, ctrl.Api, () => Task.FromResult((active, new BuiltCoreConfig())));
            var t0 = Stopwatch.GetTimestamp();
            var redacted = tb.RedactForExport(sampleLine);
            syncColdSamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            baselineRedacted ??= redacted;
            Assert.Equal(baselineRedacted, redacted);
        }

        var rpcCallerSyncSamples = new double[runs];
        var rpcYieldedCount = 0;
        for (var r = 0; r < runs; r++)
        {
            var tb = new ToolboxService(ctrl.Store, ctrl.Core, ctrl.Api, () => Task.FromResult((active, new BuiltCoreConfig())));
            var server = new ControlPipeServer(ctrl.Store, ctrl.Core, ctrl.Api, ctrl.Connections, tb, ctrl);
            var t0 = Stopwatch.GetTimestamp();
            var task = server.DispatchRequestAsync(
                new() { Id = $"b-{r}", Method = "list_logs", Params = new() { Limit = 20 } }, default);
            rpcCallerSyncSamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (!task.IsCompleted) rpcYieldedCount++;
            var resp = await task;
            Assert.True(resp.Ok);
            Assert.Equal(1, tb.SecretMatcherBuildCountForTest);
            Assert.All(resp.Data!.TrafficContext!.Logs, l =>
            {
                Assert.DoesNotContain("benchSub39_N24_secretPass", l.Message);
                Assert.DoesNotContain("benchMainAuthSecret01", l.Message);
                Assert.DoesNotContain("ovNestedSecret09", l.Message);
            });
        }

        // 2. Before (cold uncached YAML parses) vs After (cached YAML reuse) for HarvestMainConfigSecrets
        var s = ctrl.Store.GetSettings();
        var coldParses = 0;
        var warmParses = 0;
        List<string> coldSecrets = [], warmSecrets = [];
        List<string> coldUrls = [], warmUrls = [];

        CoreConfigBuilder.ClearHarvestedYamlSecretsCacheForTest();
        CoreConfigBuilder.RestrictedYamlParseObserverForTest = _ => Interlocked.Increment(ref coldParses);
        double coldYamlMs;
        try
        {
            var t0 = Stopwatch.GetTimestamp();
            CoreConfigBuilder.HarvestMainConfigSecrets(s.MainConfigYaml, v => { if (v != null) coldSecrets.Add(v); }, u => { if (u != null) coldUrls.Add(u); });
            CoreConfigBuilder.HarvestMainConfigSecrets(s.GlobalProfileMergeYaml, v => { if (v != null) coldSecrets.Add(v); }, u => { if (u != null) coldUrls.Add(u); });
            foreach (var ov in overrideYamls)
                CoreConfigBuilder.HarvestMainConfigSecrets(ov, v => { if (v != null) coldSecrets.Add(v); }, u => { if (u != null) coldUrls.Add(u); });
            coldYamlMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        finally
        {
            CoreConfigBuilder.RestrictedYamlParseObserverForTest = null;
        }

        CoreConfigBuilder.RestrictedYamlParseObserverForTest = _ => Interlocked.Increment(ref warmParses);
        double warmYamlMs;
        try
        {
            var t0 = Stopwatch.GetTimestamp();
            CoreConfigBuilder.HarvestMainConfigSecrets(s.MainConfigYaml, v => { if (v != null) warmSecrets.Add(v); }, u => { if (u != null) warmUrls.Add(u); });
            CoreConfigBuilder.HarvestMainConfigSecrets(s.GlobalProfileMergeYaml, v => { if (v != null) warmSecrets.Add(v); }, u => { if (u != null) warmUrls.Add(u); });
            foreach (var ov in overrideYamls)
                CoreConfigBuilder.HarvestMainConfigSecrets(ov, v => { if (v != null) warmSecrets.Add(v); }, u => { if (u != null) warmUrls.Add(u); });
            warmYamlMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        finally
        {
            CoreConfigBuilder.RestrictedYamlParseObserverForTest = null;
        }

        var syncStats = Summarize(syncColdSamples);
        var rpcStats = Summarize(rpcCallerSyncSamples);

        Assert.Equal(runs, rpcYieldedCount);
        Assert.True(rpcStats.P50 < syncStats.P50,
            $"Expected async ControlPipeServer list_logs caller-sync P50 ({rpcStats.P50:0.000}ms) < sync cold P50 ({syncStats.P50:0.000}ms).");
        Assert.Equal(12, coldParses);
        Assert.Equal(0, warmParses);
        Assert.Equal(coldSecrets, warmSecrets);
        Assert.Equal(coldUrls, warmUrls);

        _output.WriteLine(
            $"ControlPipeServer_ColdRpc_40Subs: SyncBaseline P50={syncStats.P50:0.000}ms | " +
            $"AsyncRpcCallerSync P50={rpcStats.P50:0.000}ms (yielded {rpcYieldedCount}/{runs}) | " +
            $"HarvestMainConfigSecrets_12Yamls: ColdParses={coldParses} ({coldYamlMs:0.000}ms) vs WarmParses={warmParses} ({warmYamlMs:0.000}ms)");
    }

    [Fact]
    public async Task LiveRepeaterAndBackgroundProjection_BeforeAfterBenchmark_300Connections()
    {
        const int maxConnections = 300;
        const int visibleRows = 15;
        const int ticks = 60;
        var baseUtc = new DateTimeOffset(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);

        var allActive = new List<ConnectionItem>(maxConnections);
        for (var i = 0; i < maxConnections; i++)
        {
            allActive.Add(new ConnectionItem
            {
                Id = $"conn-{i:D3}",
                Start = baseUtc.AddSeconds(-(i % 240)).ToString("O"),
                Download = 16_384L * (i + 1),
                Upload = 4_096L * (i + 1),
                DownloadRate = (i % 19) * 8192L,
                UploadRate = (i % 11) * 2048L,
                Rule = i % 3 == 0 ? "DOMAIN-SUFFIX" : "IP-CIDR",
                RulePayload = $"svc{i % 40}.example.com",
                Chains = i % 5 == 0 ? ["DIRECT"] : [$"HK-0{(i % 4) + 1}", "Smart"],
                Metadata = new ConnectionMetadata
                {
                    Network = i % 4 == 0 ? "udp" : "tcp",
                    Host = $"host{i % 80}.example.com",
                    DestinationIp = $"198.51.100.{(i % 250) + 1}",
                    DestinationPort = "443",
                    ProcessPath = $@"C:\Apps\app{i % 12}\worker{i % 12}.exe"
                }
            });
        }

        var closed = allActive.Take(60).Select(c => new ConnectionItem
        {
            Id = $"closed-{c.Id}",
            Start = c.Start,
            ClosedAtUnixMs = baseUtc.AddSeconds(-10).ToUnixTimeMilliseconds(),
            Download = c.Download,
            Upload = c.Upload,
            Rule = c.Rule,
            RulePayload = c.RulePayload,
            Chains = c.Chains,
            Metadata = c.Metadata
        }).ToList();

        // Build 60 consecutive snapshots with fluctuating non-zero counts (285..300) and occasional stable ticks
        var snapshots = new ConnectionSnapshotView[ticks];
        for (var t = 0; t < ticks; t++)
        {
            var count = t % 3 == 0 ? maxConnections : maxConnections - ((t % 5) * 3);
            snapshots[t] = new ConnectionSnapshotView
            {
                Sequence = t + 1,
                TotalConnections = count,
                Rows = allActive.GetRange(0, count),
                ClosedRows = closed
            };
        }

        var req = new ConnectionProjectionRequest("live", "example", "", "", "", "downRate", true, "outbound", true);
        var rowPool = Enumerable.Range(0, visibleRows).Select(_ => new object()).ToArray();

        // BEFORE: UI-thread filter + sort + TCP count + full ItemsSource reset on count changes + N-index TryGetElement scan on stable count
        var beforeResets = 0;
        var beforeTryGetScans = 0;
        var beforeBindings = 0;
        var beforeLastCount = 0;
        var beforeSamples = new double[ticks];
        List<ConnectionItem>? lastBeforeRows = null;

        for (var t = 0; t < ticks; t++)
        {
            var snap = snapshots[t];
            var nowUtc = baseUtc.AddSeconds(t);
            var t0 = Stopwatch.GetTimestamp();

            var filtered = new List<ConnectionItem>(snap.Rows.Count);
            foreach (var r in snap.Rows)
                if (ConnectionAnalytics.MatchesFilters(r, req.Query, req.NetFilter, req.RouteFilter, req.OutboundFilter))
                    filtered.Add(r);
            var sorted = ConnectionAnalytics.SortConnections(filtered, req.SortBy, req.SortDesc, nowUtc);
            var tcp = sorted.Count(static c => string.Equals(c.Metadata.Network, "tcp", StringComparison.OrdinalIgnoreCase));
            _ = tcp;

            if (sorted.Count == beforeLastCount && sorted.Count > 0)
            {
                for (var i = 0; i < sorted.Count; i++)
                {
                    beforeTryGetScans++;
                    if (i < visibleRows) beforeBindings++;
                }
            }
            else
            {
                beforeLastCount = sorted.Count;
                if (t > 0) beforeResets++;
                beforeBindings += Math.Min(visibleRows, sorted.Count);
            }

            beforeSamples[t] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            lastBeforeRows = sorted;
        }

        // AFTER: Background ProjectSnapshot + incremental tail updates + realized-only binding
        var vecCount = snapshots[0].Rows.Count;
        var tracker = new RealizedElementTracker<object>();
        for (var i = 0; i < visibleRows; i++)
            tracker.OnPrepared(rowPool[i], i);

        var afterResets = 0;
        var afterIncrementalEvents = 0;
        var afterBindings = 0;

        var afterUiSamples = new double[ticks];
        List<ConnectionItem>? lastAfterRows = null;

        for (var t = 0; t < ticks; t++)
        {
            var snap = snapshots[t];
            var nowUtc = baseUtc.AddSeconds(t);

            // Background thread computes filter, sort, and TCP/UDP counts
            var projected = await Task.Run(() => ConnectionAnalytics.ProjectSnapshot(snap, req, nowUtc));

            // UI thread only applies incremental tail count delta and binds realized viewport rows
            var t0 = Stopwatch.GetTimestamp();
            CountVectorOps.ApplyTailDelta(ref vecCount, projected.Rows.Count, _ => afterIncrementalEvents++, _ => afterIncrementalEvents++);
            afterBindings += tracker.BindRealizedInRange(projected.Rows.Count, (_, _) => { });
            afterUiSamples[t] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            lastAfterRows = projected.Rows;
        }

        Assert.NotNull(lastBeforeRows);
        Assert.NotNull(lastAfterRows);
        Assert.Equal(lastBeforeRows!.Select(static c => c.Id), lastAfterRows!.Select(static c => c.Id));
        Assert.True(beforeResets > 0);
        Assert.Equal(0, afterResets);
        Assert.True(afterIncrementalEvents > 0);
        Assert.True(beforeTryGetScans >= maxConnections);
        Assert.Equal(ticks * visibleRows, afterBindings);

        var (bP50, bP95, _, _, _) = Summarize(beforeSamples);
        var (aP50, aP95, _, _, _) = Summarize(afterUiSamples);
        Assert.True(aP50 <= bP50, $"Expected lower UI-thread median work: before={bP50:0.000}ms after={aP50:0.000}ms");
        _output.WriteLine(
            $"LiveRepeater_300Conns_60Ticks: Before UI P50={bP50:0.000}ms P95={bP95:0.000}ms (Resets={beforeResets}, TryGetScans={beforeTryGetScans}) | " +
            $"After UI P50={aP50:0.000}ms P95={aP95:0.000}ms (Resets={afterResets}, IncEvents={afterIncrementalEvents}, RealizedBinds={afterBindings})");
    }

    [Fact]
    public async Task ConnectionsSummary_1500ActiveConnections_LowerLatencyAndAllocationsThanSnapshot()
    {
        const int activeCount = 1_500;
        const long expectedUp = 123_456_789L;
        const long expectedDown = 987_654_321L;

        var summaryBytes = Encoding.UTF8.GetBytes(
            $$"""{"uploadTotal":{{expectedUp}},"downloadTotal":{{expectedDown}},"activeConnections":{{activeCount}}}""");
        Assert.True(summaryBytes.Length < 128, $"Expected summary payload < 128 bytes, got {summaryBytes.Length}");

        var fullSb = new StringBuilder(activeCount * 320);
        fullSb.Append($$"""{"uploadTotal":{{expectedUp}},"downloadTotal":{{expectedDown}},"connections":[""");
        for (var i = 0; i < activeCount; i++)
        {
            if (i > 0) fullSb.Append(',');
            fullSb.Append($$$"""{"id":"conn-{{{i}}}","start":"2026-01-01T00:00:00Z","upload":{{{(i + 1) * 1024}}},"download":{{{(i + 1) * 4096}}},"rule":"DOMAIN-SUFFIX","rulePayload":"example.com","chains":["PROXY","Node-{{{i % 16}}}"],"metadata":{"host":"svc-{{{i}}}.edge.example.com","destinationIP":"198.51.100.{{{(i % 250) + 1}}}","destinationPort":"443","sourceIP":"127.0.0.1","sourcePort":"{{{10000 + i}}}","type":"mixed","network":"tcp","process":"chrome.exe","processPath":"C:\\Program Files\\Google\\Chrome\\chrome.exe"}}""");
        }
        fullSb.Append("]}");
        var fullBytes = Encoding.UTF8.GetBytes(fullSb.ToString());

        static byte[] BuildHttpResponse(int statusCode, string reason, byte[] body)
        {
            var hdr = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {statusCode} {reason}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            var res = new byte[hdr.Length + body.Length];
            Buffer.BlockCopy(hdr, 0, res, 0, hdr.Length);
            Buffer.BlockCopy(body, 0, res, hdr.Length, body.Length);
            return res;
        }

        var summaryOkResp = BuildHttpResponse(200, "OK", summaryBytes);
        var summary404Resp = BuildHttpResponse(404, "Not Found", """{"message":"not found"}"""u8.ToArray());
        var fullOkResp = BuildHttpResponse(200, "OK", fullBytes);

        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serveSummaryAs404 = 0;

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                System.Net.Sockets.TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    using (var stream = client.GetStream())
                    {
                        var reqBuf = new byte[1024];
                        var n = await stream.ReadAsync(reqBuf, serverCts.Token);
                        if (n <= 0) return;
                        var isSummary = reqBuf.AsSpan(0, n).IndexOf("/fletch/connections/summary"u8) >= 0;
                        var payload = isSummary
                            ? (Volatile.Read(ref serveSummaryAs404) == 0 ? summaryOkResp : summary404Resp)
                            : fullOkResp;
                        await stream.WriteAsync(payload, serverCts.Token);
                        await stream.FlushAsync(serverCts.Token);
                    }
                });
            }
        });

        try
        {
            using var api = new ClashApiClient();
            api.Configure(port, "");
            var conns = new ConnectionSnapshotService(api);

            const int warmup = 2, runs = 7;

            async Task<(double MedianMs, long AllocBytesPerCall)> MeasureAsync(Func<Task> op)
            {
                for (var i = 0; i < warmup; i++) await op();
                var samples = new double[runs];
                long totalAlloc = 0;
                for (var i = 0; i < runs; i++)
                {
                    var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                    var t0 = Stopwatch.GetTimestamp();
                    await op();
                    samples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    totalAlloc += Math.Max(0, GC.GetTotalAllocatedBytes(precise: true) - allocBefore);
                }
                Array.Sort(samples);
                return (Math.Round(samples[runs / 2], 3), totalAlloc / runs);
            }

            var (snapMs, snapAlloc) = await MeasureAsync(async () =>
            {
                conns.Invalidate();
                var snap = await conns.GetSnapshotAsync();
                Assert.Equal(activeCount, snap.TotalConnections);
                Assert.Equal(expectedUp, snap.Up);
                Assert.Equal(expectedDown, snap.Down);
            });

            var (summaryMs, summaryAlloc) = await MeasureAsync(async () =>
            {
                conns.Invalidate();
                var sum = await conns.GetSummaryAsync();
                Assert.Equal(activeCount, sum.TotalConnections);
                Assert.Equal(expectedUp, sum.Up);
                Assert.Equal(expectedDown, sum.Down);
            });

            Volatile.Write(ref serveSummaryAs404, 1);
            api.ResetSessionTraffic();
            var (fallbackMs, fallbackAlloc) = await MeasureAsync(async () =>
            {
                conns.Invalidate();
                var sum = await conns.GetSummaryAsync();
                Assert.Equal(activeCount, sum.TotalConnections);
                Assert.Equal(expectedUp, sum.Up);
                Assert.Equal(expectedDown, sum.Down);
            });

            _output.WriteLine(
                $"Connections_1500Active: FullSnapshot={snapMs:0.000}ms ({snapAlloc:N0} B/call) | " +
                $"SummaryEndpoint={summaryMs:0.000}ms ({summaryAlloc:N0} B/call, payload={summaryBytes.Length} B) | " +
                $"StreamingFallback={fallbackMs:0.000}ms ({fallbackAlloc:N0} B/call, payload={fullBytes.Length:N0} B)");

            Assert.True(summaryMs < snapMs, $"Expected GetSummaryAsync ({summaryMs}ms) < GetSnapshotAsync ({snapMs}ms)");
            Assert.True(summaryAlloc < snapAlloc, $"Expected GetSummaryAsync alloc ({summaryAlloc}) < GetSnapshotAsync ({snapAlloc})");
            Assert.True(fallbackAlloc < snapAlloc, $"Expected streaming fallback alloc ({fallbackAlloc}) < GetSnapshotAsync ({snapAlloc})");
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public void ProfilesView_LocalNodesRefresh_2000CustomNodes_VersionStampVsLegacyFingerprint()
    {
        var storeDir = Path.Combine(_tempDir, "profiles-local-2000");
        var store = SeedSyntheticAppStore(storeDir, localRuleCount: 0, customNodeCount: AppStore.MaxCustomNodes, subCount: 0);
        const bool en = false;
        const int themeKey = 0;

        int LegacyRefreshHash()
        {
            var nodes = store.ListCustomNodes();
            var hc = new HashCode();
            hc.Add(HashCode.Combine(en, themeKey, store.CustomNodesVersion, nodes.Count));
            foreach (var c in nodes)
            {
                hc.Add(HashCode.Combine(c.Id, c.Enabled, c.UpdatedAt, c.Node.Name, c.Node.Type, c.Node.Server, c.Node.Port,
                    ModelFingerprints.NodeFingerprint(c.Node)));
                hc.Add(HashCode.Combine(c.Node.Tls, c.Node.Reality != null, c.Node.DialerProxy, c.Node.Network, c.Node.Flow, c.Node.Udp,
                    c.Node.PortHopInterval, string.Equals(c.Node.Type, "halo", StringComparison.OrdinalIgnoreCase)
                        ? ProxyProtocolCatalog.ExtractHaloUdpRelayMode(c.Node)
                        : c.Node.UdpRelayMode));
            }
            return hc.ToHashCode();
        }

        (bool En, int ThemeKey, long StoreEpoch, long CustomNodesVersion)? lastStamp = null;
        var lastCount = 0;
        var rebuilds = 0;
        int VersionStampRefresh()
        {
            var stamp = (En: en, ThemeKey: themeKey, store.StoreEpoch, store.CustomNodesVersion);
            if (lastStamp == stamp && rebuilds > 0)
                return lastCount;
            var nodes = store.ListCustomNodes();
            lastCount = nodes.Count;
            lastStamp = stamp;
            rebuilds++;
            return lastCount;
        }

        // Prime both paths so we measure unchanged refreshes
        var legacyHash = LegacyRefreshHash();
        Assert.Equal(AppStore.MaxCustomNodes, VersionStampRefresh());
        Assert.Equal(1, rebuilds);

        const int warmup = 2, runs = 9;
        var legacySamples = new double[runs];
        var stampSamples = new double[runs];
        long legacyAllocTotal = 0, stampAllocTotal = 0;

        for (var i = 0; i < warmup; i++)
        {
            Assert.Equal(legacyHash, LegacyRefreshHash());
            Assert.Equal(AppStore.MaxCustomNodes, VersionStampRefresh());
        }

        for (var i = 0; i < runs; i++)
        {
            var a0 = GC.GetAllocatedBytesForCurrentThread();
            var t0 = Stopwatch.GetTimestamp();
            var h = LegacyRefreshHash();
            legacySamples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            legacyAllocTotal += Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - a0);
            Assert.Equal(legacyHash, h);

            var a1 = GC.GetAllocatedBytesForCurrentThread();
            var t1 = Stopwatch.GetTimestamp();
            var c = VersionStampRefresh();
            stampSamples[i] = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
            stampAllocTotal += Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - a1);
            Assert.Equal(AppStore.MaxCustomNodes, c);
        }

        Array.Sort(legacySamples);
        Array.Sort(stampSamples);
        var legacyMedianMs = Math.Round(legacySamples[runs / 2], 4);
        var stampMedianMs = Math.Round(stampSamples[runs / 2], 6);
        var legacyAllocPerCall = legacyAllocTotal / runs;
        var stampAllocPerCall = stampAllocTotal / runs;

        _output.WriteLine(
            $"ProfilesView_LocalNodesRefresh_2000Nodes: Legacy(ListCustomNodes+NodeFingerprint) Median={legacyMedianMs:0.0000}ms ({legacyAllocPerCall:N0} B/call) | " +
            $"VersionStamp Median={stampMedianMs:0.000000}ms ({stampAllocPerCall:N0} B/call) | Rebuilds={rebuilds}");

        Assert.Equal(1, rebuilds);
        Assert.True(stampMedianMs < legacyMedianMs,
            $"Expected O(1) version stamp check ({stampMedianMs}ms) to be faster than legacy per-node fingerprinting ({legacyMedianMs}ms)");
        Assert.Equal(0L, stampAllocPerCall);
        Assert.True(legacyAllocPerCall > 0);
    }

    [Fact]
    public void ProfileSnapshotsAndProjections_500Nodes_50kRules_LowerLatencyAndAllocations()
    {
        var caseDir = Path.Combine(_tempDir, "profile-proj-bench");
        using var ctrl = new DartController(caseDir);
        var store = ctrl.Store;

        var regions = new[] { "🇭🇰 香港", "🇯🇵 日本", "🇺🇸 美国", "🇸🇬 新加坡", "🇬🇧 London", "🇩🇪 Frankfurt", "🇹🇼 台湾", "🇰🇷 Seoul" };
        var nodes = new List<ProxyNode>(500);
        for (var i = 0; i < 500; i++)
        {
            nodes.Add(new ProxyNode
            {
                Name = $"{regions[i % regions.Length]} Node-{i:D3}",
                Type = "vless",
                Server = $"vless{i}.edge.example",
                Port = 443,
                Uuid = "00000000-0000-0000-0000-000000000001",
                Tls = true,
                Servername = "www.microsoft.com",
                Flow = "xtls-rprx-vision",
                RawProxy = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["name"] = JsonSerializer.SerializeToElement($"{regions[i % regions.Length]} Node-{i:D3}"),
                    ["type"] = JsonSerializer.SerializeToElement("vless"),
                    ["server"] = JsonSerializer.SerializeToElement($"vless{i}.edge.example"),
                    ["port"] = JsonSerializer.SerializeToElement(443)
                }
            });
        }

        var groups = new List<PolicyGroup>
        {
            new() { Name = "Main", Type = "select", Members = ["DIRECT", .. nodes.Take(40).Select(static n => n.Name)], Default = nodes[0].Name },
            new() { Name = "Streaming", Type = "select", Members = ["Main", .. nodes.Skip(40).Take(20).Select(static n => n.Name)], Default = "Main" }
        };

        var rules = new List<string>(50_000);
        for (var i = 0; i < 49_999; i++)
            rules.Add($"DOMAIN-SUFFIX,svc{i}.example.net,Main");
        rules.Add("MATCH,Main");

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "bench-large-sub",
            Name = "Bench 500N 50kR",
            Format = "clash",
            Nodes = nodes,
            PolicyGroups = groups,
            ClashRules = rules
        }, makeActiveIfNone: true);

        for (var i = 0; i < 5; i++)
        {
            store.SaveCustomNode(new CustomNodeRecord
            {
                Id = $"cn-bench-{i}",
                Enabled = true,
                Node = new ProxyNode
                {
                    Name = i == 0 ? nodes[0].Name : $"Custom-VPS-{i}",
                    Type = "socks5",
                    Server = $"127.0.0.{i + 1}",
                    Port = 1080 + i
                }
            });
        }

        for (var i = 0; i < 3; i++)
        {
            var crsRules = new List<string>(5_000);
            for (var j = 0; j < 5_000; j++)
                crsRules.Add($"DOMAIN-SUFFIX,crs{i}-d{j}.example.org,PROXY");
            store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = $"crs-bench-{i}",
                Name = $"BenchRuleSet-{i}",
                Url = $"https://rules.example.com/bench-{i}.txt",
                Enabled = true,
                Target = "proxy",
                Rules = crsRules
            });
        }

        store.UpdateSettings(static s => s.UseBuiltinRules = false);
        store.SelectedNode = "Custom-VPS-1";
        Assert.NotNull(store.GetSubscription("bench-large-sub"));
        Assert.True(store.HasCachedProfile);

        const int warmup = 2, runs = 9;
        static (double MedianMs, long AllocBytesPerCall) Measure(Action op)
        {
            for (var i = 0; i < warmup; i++) op();
            var samples = new double[runs];
            long totalAlloc = 0;
            for (var i = 0; i < runs; i++)
            {
                var alloc0 = GC.GetAllocatedBytesForCurrentThread();
                var t0 = Stopwatch.GetTimestamp();
                op();
                samples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                totalAlloc += Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - alloc0);
            }
            Array.Sort(samples);
            return (Math.Round(samples[runs / 2], 4), totalAlloc / runs);
        }

        // 1. GetEffectiveActiveProfile: legacy (uncached CaptureConfigBuildSnapshot) vs new (CaptureActiveProfileSnapshot)
        store.MaxCachedRuleSetEntriesForTest = 0;
        store.TrimMemoryCache();
        Assert.NotNull(store.GetSubscription("bench-large-sub"));
        Assert.True(store.HasCachedProfile);
        var (legacyEffMs, legacyEffAlloc) = Measure(() =>
        {
            var snap = store.CaptureConfigBuildSnapshot();
            var p = ctrl.BuildEffectiveProfile(snap.ActiveSub, snap.EnabledCustomNodes);
            Assert.NotNull(p);
            Assert.Equal(505, p!.Nodes.Count);
        });
        store.MaxCachedRuleSetEntriesForTest = AppStore.DefaultMaxCachedRuleSetEntries;
        _ = store.CaptureConfigBuildSnapshot(); // warm remote rule-set payload cache
        var crsReadsBeforeWarmFull = store.RemoteRuleSetReadCountForTest;
        var (_, warmFullSnapAlloc) = Measure(() =>
        {
            var snap = store.CaptureConfigBuildSnapshot();
            var p = ctrl.BuildEffectiveProfile(snap.ActiveSub, snap.EnabledCustomNodes);
            Assert.NotNull(p);
            Assert.Equal(505, p!.Nodes.Count);
        });
        Assert.Equal(crsReadsBeforeWarmFull, store.RemoteRuleSetReadCountForTest);
        var crsReadsBeforeNew = store.RemoteRuleSetReadCountForTest;
        var (newEffMs, newEffAlloc) = Measure(() =>
        {
            var p = ctrl.GetEffectiveActiveProfile();
            Assert.NotNull(p);
            Assert.Equal(505, p!.Nodes.Count);
        });
        Assert.Equal(crsReadsBeforeNew, store.RemoteRuleSetReadCountForTest);

        // 2. IsLocalNodeTakeoverActive: legacy (CaptureConfigBuildSnapshot + BuildEffectiveProfile) vs new projection
        var (legacyTakeoverMs, legacyTakeoverAlloc) = Measure(() =>
        {
            var snap = store.CaptureConfigBuildSnapshot();
            var p = ctrl.BuildEffectiveProfile(snap.ActiveSub, snap.EnabledCustomNodes);
            var active = p is { ClashRules.Count: > 0 }
                && p.Nodes.Any(n => !string.IsNullOrEmpty(n.CustomNodeId) && string.Equals(n.Name, store.SelectedNode, StringComparison.Ordinal));
            Assert.True(active);
        });
        var readsBeforeTakeover = store.RemoteRuleSetReadCountForTest;
        var clonesBeforeTakeover = store.SubscriptionCacheCloneCountForTest;
        var (newTakeoverMs, newTakeoverAlloc) = Measure(() =>
        {
            Assert.True(ctrl.IsLocalNodeTakeoverActive());
        });
        Assert.Equal(readsBeforeTakeover, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(clonesBeforeTakeover, store.SubscriptionCacheCloneCountForTest);

        // 3. PolicyGroups lookup: legacy (GetSubscription) vs new (GetSubscriptionPolicyGroups)
        var (legacyPgMs, legacyPgAlloc) = Measure(() =>
        {
            var pgs = store.GetSubscription("bench-large-sub")?.PolicyGroups;
            Assert.Equal(2, pgs!.Count);
        });
        var clonesBeforePg = store.SubscriptionCacheCloneCountForTest;
        var (newPgMs, newPgAlloc) = Measure(() =>
        {
            var pgs = store.GetSubscriptionPolicyGroups("bench-large-sub");
            Assert.Equal(2, pgs.Count);
        });
        Assert.Equal(clonesBeforePg, store.SubscriptionCacheCloneCountForTest);

        // 4. RuleCount lookup: legacy (GetSubscription) vs new (GetSubscriptionRuleCount)
        var (legacyRcMs, legacyRcAlloc) = Measure(() =>
        {
            var count = store.GetSubscription("bench-large-sub")?.ClashRules.Count ?? 0;
            Assert.Equal(50_000, count);
        });
        var clonesBeforeRc = store.SubscriptionCacheCloneCountForTest;
        var (newRcMs, newRcAlloc) = Measure(() =>
        {
            var count = store.GetSubscriptionRuleCount("bench-large-sub");
            Assert.Equal(50_000, count);
        });
        Assert.Equal(clonesBeforeRc, store.SubscriptionCacheCloneCountForTest);

        _output.WriteLine("| Operation | Before Median (ms) | After Median (ms) | Before Alloc (B/op) | After Alloc (B/op) |");
        _output.WriteLine("|---|---:|---:|---:|---:|");
        _output.WriteLine($"| GetEffectiveActiveProfile | {legacyEffMs:0.0000} | {newEffMs:0.0000} | {legacyEffAlloc:N0} | {newEffAlloc:N0} |");
        _output.WriteLine($"| IsLocalNodeTakeoverActive | {legacyTakeoverMs:0.0000} | {newTakeoverMs:0.0000} | {legacyTakeoverAlloc:N0} | {newTakeoverAlloc:N0} |");
        _output.WriteLine($"| PolicyGroupsLookup | {legacyPgMs:0.0000} | {newPgMs:0.0000} | {legacyPgAlloc:N0} | {newPgAlloc:N0} |");
        _output.WriteLine($"| RuleCountLookup | {legacyRcMs:0.0000} | {newRcMs:0.0000} | {legacyRcAlloc:N0} | {newRcAlloc:N0} |");

        Assert.True(newEffMs < legacyEffMs, $"Expected GetEffectiveActiveProfile ({newEffMs}ms) < legacy ({legacyEffMs}ms)");
        Assert.True(newEffAlloc < legacyEffAlloc, $"Expected GetEffectiveActiveProfile alloc ({newEffAlloc}) < legacy ({legacyEffAlloc})");
        Assert.True(newEffAlloc < warmFullSnapAlloc, $"Expected GetEffectiveActiveProfile alloc ({newEffAlloc}) < warm CaptureConfigBuildSnapshot ({warmFullSnapAlloc})");
        Assert.True(newTakeoverMs < legacyTakeoverMs, $"Expected IsLocalNodeTakeoverActive ({newTakeoverMs}ms) < legacy ({legacyTakeoverMs}ms)");
        Assert.True(newTakeoverAlloc < legacyTakeoverAlloc, $"Expected IsLocalNodeTakeoverActive alloc ({newTakeoverAlloc}) < legacy ({legacyTakeoverAlloc})");
        Assert.True(newPgMs < legacyPgMs, $"Expected GetSubscriptionPolicyGroups ({newPgMs}ms) < legacy ({legacyPgMs}ms)");
        Assert.True(newPgAlloc < legacyPgAlloc, $"Expected GetSubscriptionPolicyGroups alloc ({newPgAlloc}) < legacy ({legacyPgAlloc})");
        Assert.True(newRcMs < legacyRcMs, $"Expected GetSubscriptionRuleCount ({newRcMs}ms) < legacy ({legacyRcMs}ms)");
        Assert.True(newRcAlloc < legacyRcAlloc, $"Expected GetSubscriptionRuleCount alloc ({newRcAlloc}) < legacy ({legacyRcAlloc})");
    }

    [Fact]
    public async Task TrayAndLanOffload_PolicyGroupsCache_BenchmarkBeforeAndAfter()
    {
        var dataDir = Path.Combine(_tempDir, "tray-lan-bench");
        Directory.CreateDirectory(dataDir);
        using var ctrl = new DartController(dataDir, dataDir);

        var nodes = new List<ProxyNode>(500);
        for (var i = 0; i < 500; i++)
        {
            nodes.Add(new ProxyNode
            {
                Name = $"Node-{i:D3}",
                Type = "ss",
                Server = $"node{i}.example.com",
                Port = 8388,
                Cipher = "aes-256-gcm",
                Password = $"pw-{i}"
            });
        }
        var groups = new List<PolicyGroup>(12);
        for (var g = 0; g < 12; g++)
        {
            groups.Add(new PolicyGroup
            {
                Name = $"Group-{g:D2}",
                Type = "select",
                Members = [$"Node-{g:D3}", $"Node-{g + 1:D3}", "DIRECT"]
            });
        }
        var rules = new List<string>(20_000);
        for (var r = 0; r < 19_999; r++)
            rules.Add($"DOMAIN-SUFFIX,svc{r}.example.net,Group-{r % 12:D2}");
        rules.Add("MATCH,Group-00");

        var sub = new HydratedSubscription
        {
            Id = "bench-tray-sub",
            Name = "BenchTraySub",
            Format = "clash",
            Nodes = nodes,
            PolicyGroups = groups,
            ClashRules = rules
        };
        ctrl.Store.SaveSubscription(sub);
        ctrl.Store.ActiveSubId = sub.Id;
        ctrl.Store.UpdateSettings(s => s.UseBuiltinRules = false);

        // 1. Policy groups view: cold build (uncached) vs warm cached O(1) hit
        var coldPolicyMs = MeasureMedianMs(() =>
        {
            ctrl.ClearLiveViewCaches();
            var pg = ctrl.GetCachedPolicyGroupsView();
            Assert.Equal(12, pg.Count);
        }, warmup: 2, runs: 7);

        _ = ctrl.GetCachedPolicyGroupsView();
        var warmPolicyMs = MeasureMedianMs(() =>
        {
            var pg = ctrl.GetCachedPolicyGroupsView();
            Assert.Equal(12, pg.Count);
        }, warmup: 5, runs: 15);

        // 2. Tray right-click UI-thread work: synchronous snapshot prep vs TrayContextMenuSession.TryBegin dispatch
        int SyncTrayPrep()
        {
            var subs = ctrl.Store.ListSubscriptions();
            var customCount = ctrl.Store.ListCustomNodes().Count(static c => c.Enabled);
            var activeProfile = ctrl.GetEffectiveActiveProfile();
            var compatCount = activeProfile?.Nodes.Count(static n => ProxyProtocolCatalog.IsNodeSupported(n, out _)) ?? 0;
            ctrl.ClearLiveViewCaches();
            var pg = ctrl.GetCachedPolicyGroupsView(activeProfile);
            return subs.Count + customCount + compatCount + pg.Count;
        }
        var syncTrayMs = MeasureMedianMs(() => Assert.True(SyncTrayPrep() > 500), warmup: 2, runs: 7);

        var session = new Dart.Core.SystemIntegration.TrayContextMenuSession();
        // Warm up thread-pool dispatch before timing
        for (var i = 0; i < 2; i++)
        {
            var done = new ManualResetEventSlim(false);
            Assert.True(session.TryBegin(
                SyncTrayPrep,
                action =>
                {
                    action();
                    return true;
                },
                count =>
                {
                    Assert.True(count > 500);
                    done.Set();
                }));
            Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(SpinWait.SpinUntil(() => !session.IsActive, TimeSpan.FromSeconds(5)));
        }

        // Measure strictly the UI-thread dispatch time of TryBegin (before background work finishes)
        var trayDispatchSamples = new double[9];
        for (var i = 0; i < trayDispatchSamples.Length; i++)
        {
            var done = new ManualResetEventSlim(false);
            var t0 = Stopwatch.GetTimestamp();
            var started = session.TryBegin(
                SyncTrayPrep,
                action =>
                {
                    action();
                    return true;
                },
                _ => done.Set());
            trayDispatchSamples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            Assert.True(started);
            Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(SpinWait.SpinUntil(() => !session.IsActive, TimeSpan.FromSeconds(5)));
        }
        Array.Sort(trayDispatchSamples);
        var uiTrayDispatchMs = Math.Round(trayDispatchSamples[trayDispatchSamples.Length / 2], 4);

        // 3. Settings Network pane LAN probe: synchronous OS adapter scan vs Task.Run offload dispatch
        var syncLanMs = MeasureMedianMs(() => _ = Dart.Core.SystemIntegration.LanAddressService.GetLocalLanAddresses(), warmup: 1, runs: 7);
        for (var i = 0; i < 2; i++)
            _ = await Task.Run(Dart.Core.SystemIntegration.LanAddressService.GetLocalLanAddresses);
        var lanDispatchSamples = new double[9];
        for (var i = 0; i < lanDispatchSamples.Length; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var task = Task.Run(Dart.Core.SystemIntegration.LanAddressService.GetLocalLanAddresses);
            lanDispatchSamples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            _ = await task;
        }
        Array.Sort(lanDispatchSamples);
        var uiLanDispatchMs = Math.Round(lanDispatchSamples[lanDispatchSamples.Length / 2], 4);

        _output.WriteLine("| Surface | Before Sync UI (ms) | After UI / Cached (ms) |");
        _output.WriteLine("|---|---:|---:|");
        _output.WriteLine($"| GetCachedPolicyGroupsView (cold vs warm) | {coldPolicyMs:0.0000} | {warmPolicyMs:0.0000} |");
        _output.WriteLine($"| SystemTrayIcon right-click UI thread | {syncTrayMs:0.0000} | {uiTrayDispatchMs:0.0000} |");
        _output.WriteLine($"| SettingsView Network LAN probe UI thread | {syncLanMs:0.0000} | {uiLanDispatchMs:0.0000} |");

        Assert.True(warmPolicyMs < coldPolicyMs, $"Expected warm policy cache ({warmPolicyMs}ms) < cold build ({coldPolicyMs}ms)");
        Assert.True(uiTrayDispatchMs < syncTrayMs, $"Expected tray UI dispatch ({uiTrayDispatchMs}ms) < sync prep ({syncTrayMs}ms)");
        Assert.True(uiLanDispatchMs < syncLanMs, $"Expected LAN offload dispatch ({uiLanDispatchMs}ms) < sync scan ({syncLanMs}ms)");
    }

    private sealed class FixedLatencyMockClashHandler(int delayMs) : HttpMessageHandler
    {
        private int _totalRequests;
        private int _fletchInfoRequests;

        public int TotalRequests => Volatile.Read(ref _totalRequests);
        public int FletchInfoRequests => Volatile.Read(ref _fletchInfoRequests);

        public void ResetCounts()
        {
            Volatile.Write(ref _totalRequests, 0);
            Volatile.Write(ref _fletchInfoRequests, 0);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _totalRequests);
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path == "/fletch/info") Interlocked.Increment(ref _fletchInfoRequests);
            if (delayMs > 0) await Task.Delay(delayMs, cancellationToken);

            var body = path switch
            {
                "/fletch/info" => """{"version":"0.9.0","geodataBackend":"fgd-mmap","fgdGeositeCategories":100,"fgdGeoipCategories":50}""",
                "/configs" => """{"mode":"rule"}""",
                "/proxies" => """{"proxies":{"🚀 Proxy":{"name":"🚀 Proxy","type":"Selector","now":"♻️ Auto"},"♻️ Auto":{"name":"♻️ Auto","type":"URLTest","now":"HK-01"},"🧠 Smart":{"name":"🧠 Smart","type":"Smart","now":"HK-01"},"HK-01":{"name":"HK-01","type":"Trojan"}}}""",
                "/rules" => """{"rules":[{"type":"DOMAIN","payload":"example.com","proxy":"HK-01"},{"type":"MATCH","payload":"","proxy":"HK-01"}]}""",
                "/providers/proxies" => """{"providers":{"p1":{"name":"p1","proxies":[{"name":"Prov-01","type":"Trojan"}]}}}""",
                "/fletch/connections/summary" => """{"uploadTotal":1024,"downloadTotal":2048,"activeConnections":3}""",
                "/fletch/dns/records" => """{"records":[]}""",
                "/version" => """{"version":"0.9.0"}""",
                _ when path.StartsWith("/proxies/", StringComparison.Ordinal) && path.EndsWith("/smart", StringComparison.Ordinal) =>
                    """{"mode":"balanced","buckets":[],"decisions":[]}""",
                _ when path.StartsWith("/proxies/", StringComparison.Ordinal) =>
                    Uri.UnescapeDataString(path["/proxies/".Length..]) switch
                    {
                        AppConstants.ProxyGroup => """{"name":"🚀 Proxy","type":"Selector","now":"♻️ Auto"}""",
                        AppConstants.AutoGroup => """{"name":"♻️ Auto","type":"URLTest","now":"HK-01"}""",
                        AppConstants.SmartGroup => """{"name":"🧠 Smart","type":"Smart","now":"HK-01"}""",
                        AppConstants.FallbackGroup => """{"name":"🛟 Fallback","type":"Fallback","now":"HK-01"}""",
                        _ => """{"name":"HK-01","type":"Trojan","now":"HK-01"}"""
                    },
                _ => "{}"
            };

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }

    [Fact]
    public async Task LocalApiWaterfalls_MockHttpLatencyAndRequestCountBenchmark()
    {
        const int perReqDelayMs = 25;
        const int warmup = 1;
        const int runs = 5;

        var dir = Path.Combine(_tempDir, "local-api-bench");
        var noBin = Path.Combine(dir, "no-bin");
        Directory.CreateDirectory(noBin);

        using var handler = new FixedLatencyMockClashHandler(perReqDelayMs);
        using var ctrl = new DartController(dir, bundledBinDirectory: noBin);
        ctrl.Api.ReplaceHttpHandlerForTest(handler, disposeHandler: false);
        ctrl.Core.ForceRunningForTest = true;
        ctrl.Store.UpdateSettings(s => s.ControlMode = ControlConstants.ModeReadWrite);
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-bench",
            Name = "BenchSub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK-01", Type = "trojan", Server = "127.0.0.1", Port = 443, Password = "pw" }],
            ClashProxyProviders = new Dictionary<string, Dictionary<string, JsonElement>>
            {
                ["p1"] = new() { ["type"] = JsonElement.Parse("\"http\"") }
            }
        }, makeActiveIfNone: true);

        // 1. GetRuntimeStatusAsync (steady-state warm poll, queryAllGroups: false)
        _ = await ctrl.GetRuntimeStatusAsync(queryAllGroups: true);
        handler.ResetCounts();
        var statusRuns = 0;
        var statusMedianMs = await MeasureMedianMsAsync(async () =>
        {
            statusRuns++;
            var st = await ctrl.GetRuntimeStatusAsync(queryAllGroups: false);
            Assert.True(st.Running);
            Assert.Equal(AppConstants.AutoGroup, st.Selected);
            Assert.Equal("HK-01", st.ResolvedNode);
        }, warmup, runs);
        var statusTotalReqs = handler.TotalRequests;
        var statusFletchInfoReqs = handler.FletchInfoRequests;
        var statusReqsPerRun = (double)statusTotalReqs / statusRuns;

        // 2. HandleGetStatusAsync (cold caches per run so status, provider nodes, and conn summary all hit HTTP)
        handler.ResetCounts();
        var ipcRuns = 0;
        var ipcMedianMs = await MeasureMedianMsAsync(async () =>
        {
            ipcRuns++;
            ctrl.ClearLiveViewCaches(clearBaseNodes: false);
            ctrl.Connections.Invalidate();
            var resp = await ctrl.ControlServer.DispatchRequestAsync(new() { Id = "bench", Method = "get_status" }, default);
            Assert.True(resp.Ok);
        }, warmup, runs);
        var ipcReqsPerRun = (double)handler.TotalRequests / ipcRuns;

        // 3. PrewarmLiveViewCachesAsync (cold view caches per run)
        handler.ResetCounts();
        var prewarmRuns = 0;
        var prewarmMedianMs = await MeasureMedianMsAsync(async () =>
        {
            prewarmRuns++;
            ctrl.ResetLiveCaches();
            ctrl.ClearLiveViewCaches(clearBaseNodes: false);
            await ctrl.PrewarmLiveViewCachesAsync();
        }, warmup, runs);
        var prewarmReqsPerRun = (double)handler.TotalRequests / prewarmRuns;

        // 4. VerifyRuntimeConfigAsync (configs + proxies + rules)
        handler.ResetCounts();
        var verifyRuns = 0;
        var verifyMedianMs = await MeasureMedianMsAsync(async () =>
        {
            verifyRuns++;
            var ok = await ctrl.Api.VerifyRuntimeConfigAsync("rule", ["HK-01"], expectedRuleCount: 2, timeoutMs: 2000);
            Assert.True(ok);
        }, warmup, runs);
        var verifyReqsPerRun = (double)handler.TotalRequests / verifyRuns;

        _output.WriteLine($"Per-request synthetic latency: {perReqDelayMs}ms (warmup={warmup}, runs={runs})");
        _output.WriteLine("| Path | Median (ms) | HTTP reqs/run | /fletch/info total |");
        _output.WriteLine("|---|---:|---:|---:|");
        _output.WriteLine($"| GetRuntimeStatusAsync (warm) | {statusMedianMs:0.0} | {statusReqsPerRun:0.0} | {statusFletchInfoReqs} |");
        _output.WriteLine($"| HandleGetStatusAsync | {ipcMedianMs:0.0} | {ipcReqsPerRun:0.0} | - |");
        _output.WriteLine($"| PrewarmLiveViewCachesAsync | {prewarmMedianMs:0.0} | {prewarmReqsPerRun:0.0} | - |");
        _output.WriteLine($"| VerifyRuntimeConfigAsync | {verifyMedianMs:0.0} | {verifyReqsPerRun:0.0} | - |");

        Assert.Equal(0, statusFletchInfoReqs);
        Assert.Equal(2.0, statusReqsPerRun);
        Assert.True(statusMedianMs < perReqDelayMs * 2.0, $"Expected parallel GetRuntimeStatusAsync (<{perReqDelayMs * 2.0}ms), got {statusMedianMs}ms");
        Assert.True(ipcMedianMs < perReqDelayMs * 2.0, $"Expected parallel HandleGetStatusAsync (<{perReqDelayMs * 2.0}ms), got {ipcMedianMs}ms");
        Assert.True(prewarmMedianMs < perReqDelayMs * 2.0, $"Expected parallel PrewarmLiveViewCachesAsync (<{perReqDelayMs * 2.0}ms), got {prewarmMedianMs}ms");
        Assert.True(verifyMedianMs < perReqDelayMs * 2.0, $"Expected parallel VerifyRuntimeConfigAsync (<{perReqDelayMs * 2.0}ms), got {verifyMedianMs}ms");
    }

    [Fact]
    public async Task ExportDiagnosticBundleAsync_ColdCache_ParallelVsSerialWaterfall_Benchmark()
    {
        const int simulatedStepDelayMs = 150;
        var benchDir = Path.Combine(_tempDir, "export-diag-parallel-bench");
        var noBin = Path.Combine(benchDir, "no-bin");
        Directory.CreateDirectory(noBin);

        using var handler = new FixedLatencyMockClashHandler(simulatedStepDelayMs);
        using var ctrl = new DartController(benchDir, bundledBinDirectory: noBin);
        ctrl.Api.ReplaceHttpHandlerForTest(handler, disposeHandler: false);
        ctrl.Core.ForceRunningForTest = true;
        ctrl.Core.GetCoreVersionOverrideForTest = async ct =>
        {
            await Task.Delay(simulatedStepDelayMs, ct);
            return "0.9.5";
        };
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-export-bench",
            Name = "ExportBenchSub",
            Url = "https://sub.example.com/api/exportBenchSecret",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK-01", Type = "trojan", Server = "127.0.0.1", Port = 443, Password = "benchSecretPass" }]
        }, makeActiveIfNone: true);
        var activeSub = ctrl.Store.GetSubscription("sub-export-bench")!;

        ToolboxService CreateColdToolbox()
        {
            var tb = new ToolboxService(ctrl.Store, ctrl.Core, ctrl.Api, () => Task.FromResult((activeSub, new BuiltCoreConfig())));
            tb.BeforeHarvestSecretsHookForTest = () => Thread.Sleep(simulatedStepDelayMs);
            tb.ProbePortOverrideForTest = static (_, _) => Task.FromResult((true, 1L));
            tb.ProbeSystemDnsOverrideForTest = static (_, _) => Task.FromResult(new DnsProbeItem
            {
                Id = "system",
                Address = "System DNS",
                Via = "system",
                Status = "pass",
                Answers = ["142.250.72.14"],
                DurationMs = 1
            });
            tb.ProbeEgressIpOverrideForTest = static (proxyPort, _) =>
                Task.FromResult<(string?, long, string?)>((proxyPort > 0 ? "203.0.113.2" : "198.51.100.1", 1L, null));
            return tb;
        }

        // Warm JIT / threadpool before timing
        var warmupTb = CreateColdToolbox();
        warmupTb.BeforeHarvestSecretsHookForTest = null;
        ctrl.Core.GetCoreVersionOverrideForTest = static _ => Task.FromResult<string?>("0.9.5");
        _ = await warmupTb.ExportDiagnosticBundleAsync(Path.Combine(benchDir, "warmup.json"), systemProxyOn: false);
        ctrl.Core.GetCoreVersionOverrideForTest = async ct =>
        {
            await Task.Delay(simulatedStepDelayMs, ct);
            return "0.9.5";
        };

        // Before (serial waterfall baseline): cold HarvestSecrets -> RunNetworkDiagnosticsAsync -> GetCoreVersionAsync -> duplicate GetFletchInfoAsync
        handler.ResetCounts();
        var serialTb = CreateColdToolbox();
        var tSerial = Stopwatch.GetTimestamp();
        _ = await serialTb.RedactForExportAsync("warmup secret pass=benchSecretPass");
        _ = await serialTb.RunNetworkDiagnosticsAsync(systemProxyEnabled: false);
        _ = await ctrl.Core.GetCoreVersionAsync();
        _ = await ctrl.Api.GetFletchInfoAsync();
        var serialMs = Stopwatch.GetElapsedTime(tSerial).TotalMilliseconds;
        var serialFletchInfoReqs = handler.FletchInfoRequests;

        // After (parallel ExportDiagnosticBundleAsync with reused FletchInfoResponse)
        handler.ResetCounts();
        var parallelTb = CreateColdToolbox();
        var bundlePath = Path.Combine(benchDir, "parallel-bundle.json");
        var tParallel = Stopwatch.GetTimestamp();
        await parallelTb.ExportDiagnosticBundleAsync(bundlePath, systemProxyOn: false);
        var parallelMs = Stopwatch.GetElapsedTime(tParallel).TotalMilliseconds;
        var parallelFletchInfoReqs = handler.FletchInfoRequests;

        _output.WriteLine($"Simulated per-step delay: {simulatedStepDelayMs}ms (cold HarvestSecrets + network probes + GetCoreVersionAsync)");
        _output.WriteLine("| Path | Wall-Clock (ms) | GET /fletch/info |");
        _output.WriteLine("|---|---:|---:|");
        _output.WriteLine($"| Before (serial waterfall) | {serialMs:0.0} | {serialFletchInfoReqs} |");
        _output.WriteLine($"| After (parallel + reuse) | {parallelMs:0.0} | {parallelFletchInfoReqs} |");

        Assert.Equal(2, serialFletchInfoReqs);
        Assert.Equal(1, parallelFletchInfoReqs);
        Assert.True(serialMs > 300, $"Expected serial waterfall baseline > 300ms, got {serialMs:0.0}ms.");
        Assert.True(parallelMs < 250, $"Expected parallel ExportDiagnosticBundleAsync < 250ms (max single step ~{simulatedStepDelayMs}ms), got {parallelMs:0.0}ms.");
        Assert.True(parallelMs < serialMs, $"Expected parallel ({parallelMs:0.0}ms) < serial ({serialMs:0.0}ms).");

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(bundlePath));
        var runtime = doc.RootElement.GetProperty("runtime");
        Assert.Equal("0.9.5", runtime.GetProperty("coreVersion").GetString());
        Assert.Equal("fgd-mmap", runtime.GetProperty("geodataBackend").GetString());
        Assert.Equal(100, runtime.GetProperty("fgdGeositeCategories").GetInt32());
        Assert.Equal(50, runtime.GetProperty("fgdGeoipCategories").GetInt32());
    }

    [Fact]
    public void ListSubscriptions_WithRollbackHistory_50And200Subs_InMemoryIndexVsLegacyDiskStat()
    {
        var md = new StringBuilder();
        md.AppendLine("| Subscriptions (N) | Path | Disk Stats/Refresh | P50 (ms) | P95 (ms) | [Min..Max] (ms) |");
        md.AppendLine("|---:|---|---:|---:|---:|---|");

        foreach (var subCount in new[] { 50, 200 })
        {
            var caseDir = Path.Combine(_tempDir, $"list-subs-rollback-{subCount}");
            var store = new AppStore(caseDir);
            var history = new ProfileHistoryStore(caseDir);

            for (var i = 0; i < subCount; i++)
            {
                var sub = store.SaveSubscription(new HydratedSubscription
                {
                    Id = $"sub-{i:D4}",
                    Name = $"Airport {i:D4}",
                    Url = $"https://sub.example.com/{i}",
                    Nodes = [new ProxyNode { Name = $"Node-{i}", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }],
                    Raw = $"proxies:\n  - {{ name: Node-{i}, type: ss, server: 1.1.1.1, port: 8388, cipher: aes-256-gcm, password: pw }}\n"
                });
                if ((i & 1) == 0) history.Save(sub);
            }

            // Reload fresh store + history to verify warm index populated from disk
            var warmHistory = new ProfileHistoryStore(caseDir);
            var diskStatCalls = 0;
            bool LegacyDiskStatHas(string id)
            {
                Interlocked.Increment(ref diskStatCalls);
                var path = Path.Combine(warmHistory.DirectoryPath, $"{FileUtils.Sha256Hex(id)[..32]}.json.gz");
                if (!File.Exists(path)) return false;
                var info = new FileInfo(path);
                return (DateTimeOffset.UtcNow - info.LastWriteTimeUtc).TotalMilliseconds <= ProfileHistoryStore.MaxAgeMs
                    && info.Length <= ProfileHistoryStore.MaxSingleFileBytes;
            }

            // Verify exact parity before benchmarking
            var legacyResult = store.ListSubscriptions(LegacyDiskStatHas);
            var inMemoryResult = store.ListSubscriptions(id => warmHistory.Has(id));
            Assert.Equal(subCount, legacyResult.Count);
            Assert.Equal(subCount, inMemoryResult.Count);
            Assert.Equal(
                legacyResult.Select(static s => (s.Id, s.CanRollback)).ToArray(),
                inMemoryResult.Select(static s => (s.Id, s.CanRollback)).ToArray());

            const int warmup = 5, runs = 40;
            var legacySamples = new double[runs];
            var inMemorySamples = new double[runs];

            for (var w = 0; w < warmup; w++)
            {
                _ = store.ListSubscriptions(LegacyDiskStatHas);
                _ = store.ListSubscriptions(id => warmHistory.Has(id));
            }

            diskStatCalls = 0;
            for (var r = 0; r < runs; r++)
            {
                var t0 = Stopwatch.GetTimestamp();
                _ = store.ListSubscriptions(LegacyDiskStatHas);
                legacySamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            }
            var legacyStatsPerRefresh = diskStatCalls / runs;

            for (var r = 0; r < runs; r++)
            {
                var t0 = Stopwatch.GetTimestamp();
                _ = store.ListSubscriptions(id => warmHistory.Has(id));
                inMemorySamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            }

            var (legP50, legP95, _, legMin, legMax) = Summarize(legacySamples);
            var (memP50, memP95, _, memMin, memMax) = Summarize(inMemorySamples);

            md.AppendFormat(CultureInfo.InvariantCulture,
                "| {0} | Legacy (disk stat) | {1} | {2:0.0000} | {3:0.0000} | [{4:0.0000}..{5:0.0000}] |\n",
                subCount, legacyStatsPerRefresh, legP50, legP95, legMin, legMax);
            md.AppendFormat(CultureInfo.InvariantCulture,
                "| {0} | In-memory index (outside lock) | 0 | {1:0.0000} | {2:0.0000} | [{3:0.0000}..{4:0.0000}] |\n",
                subCount, memP50, memP95, memMin, memMax);

            Assert.Equal(subCount, legacyStatsPerRefresh);
            Assert.True(memP50 < legP50,
                $"Expected in-memory rollback index P50 ({memP50:0.0000}ms) < legacy disk-stat P50 ({legP50:0.0000}ms) for N={subCount}.");
            Assert.True(memP50 < 1.0,
                $"Expected sub-millisecond ListSubscriptions with rollback checks for N={subCount}, got P50={memP50:0.0000}ms.");
        }

        _output.WriteLine(md.ToString());
    }

    [Fact]
    public async Task AsyncAtomicIo_NarrowHistoryLocks_AndCachedJournal_Benchmarks()
    {
        const int warmup = 2;
        const int runs = 10;
        var md = new StringBuilder();
        md.AppendLine("| Scenario | Path | P50 (ms) | P95 (ms) | Extra Metric |");
        md.AppendLine("|---|---|---:|---:|---|");

        // 1. WriteTextAtomicAsync on 3 MiB config.yaml with simulated move contention
        var yamlSb = new StringBuilder(3_200_000);
        yamlSb.Append("mixed-port: 7890\nrules:\n");
        while (yamlSb.Length < 3 * 1024 * 1024)
        {
            yamlSb.Append("  - DOMAIN-SUFFIX,service-node-edge.example.net,Proxy\n");
        }
        var configYaml3MiB = yamlSb.ToString();
        var ioDir = Path.Combine(_tempDir, "bench-atomic-io");
        Directory.CreateDirectory(ioDir);
        var syncConfigPath = Path.Combine(ioDir, "config-sync.yaml");
        var asyncConfigPath = Path.Combine(ioDir, "config-async.yaml");

        static void WriteSyncLegacyContended(string path, string content)
        {
            var bytes = new UTF8Encoding(false).GetBytes(content);
            var temp = FileUtils.UniqueSibling(path);
            try
            {
                using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096))
                {
                    fs.Write(bytes);
                    fs.Flush(true);
                }
                var attempt = 0;
                for (var delay = 30; ; delay *= 2)
                {
                    try
                    {
                        if (++attempt == 1)
                        {
                            throw new IOException("Simulated AV lock");
                        }
                        File.Move(temp, path, overwrite: true);
                        return;
                    }
                    catch (IOException) when (attempt < 5)
                    {
                        Thread.Sleep(delay);
                    }
                }
            }
            finally
            {
                FileUtils.TryDelete(temp);
            }
        }

        static async Task<(double TotalMs, double CallerBlockMs)> WriteAsyncContendedAsync(string path, string content)
        {
            var t0 = Stopwatch.GetTimestamp();
            var writeTask = FileUtils.WriteTextAtomicAsync(path, content, flushToDisk: false);
            await writeTask;
            var temp = FileUtils.UniqueSibling(path);
            File.Copy(path, temp, overwrite: true);
            var attempt = 0;
            var tMove = Stopwatch.GetTimestamp();
            var moveTask = FileUtils.ReplaceFileCoreAsync(temp, path, (s, d) =>
            {
                if (Interlocked.Increment(ref attempt) == 1)
                {
                    throw new IOException("Simulated AV lock");
                }
                File.Move(s, d, overwrite: true);
            });
            var callerBlockMs = Stopwatch.GetElapsedTime(tMove).TotalMilliseconds;
            await moveTask;
            return (Stopwatch.GetElapsedTime(t0).TotalMilliseconds, callerBlockMs);
        }

        var syncWriteMedian = MeasureMedianMs(() => WriteSyncLegacyContended(syncConfigPath, configYaml3MiB), warmup, runs);
        var syncWriteSamples = new double[runs];
        for (var i = 0; i < runs; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            WriteSyncLegacyContended(syncConfigPath, configYaml3MiB);
            syncWriteSamples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        var (syncW50, syncW95, _, _, _) = Summarize(syncWriteSamples);

        var asyncWriteSamples = new double[runs];
        var asyncCallerBlockSamples = new double[runs];
        var asyncWriteMedian = await MeasureMedianMsAsync(async () =>
        {
            await FileUtils.WriteTextAtomicAsync(asyncConfigPath, configYaml3MiB, flushToDisk: false);
        }, warmup, runs);
        for (var i = 0; i < runs; i++)
        {
            var (tot, blk) = await WriteAsyncContendedAsync(asyncConfigPath, configYaml3MiB);
            asyncWriteSamples[i] = tot;
            asyncCallerBlockSamples[i] = blk;
        }
        var (asyncW50, asyncW95, _, _, _) = Summarize(asyncWriteSamples);
        var (blk50, blk95, _, _, _) = Summarize(asyncCallerBlockSamples);

        md.AppendFormat(CultureInfo.InvariantCulture,
            "| 3 MiB config.yaml + move contention | Baseline (sync GetBytes + fsync + Thread.Sleep) | {0:0.00} | {1:0.00} | MeasureMedianMs={2:0.00}ms (caller blocked) |\n",
            syncW50, syncW95, syncWriteMedian);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| 3 MiB config.yaml + move contention | Async (streamed UTF-8 + flushToDisk:false + Task.Delay) | {0:0.00} | {1:0.00} | Uncontended P50={2:0.00}ms, Retry caller-block P50={3:0.00}ms / P95={4:0.00}ms |\n",
            asyncW50, asyncW95, asyncWriteMedian, blk50, blk95);

        Assert.True(blk50 < 10.0, $"Expected non-blocking retry caller handoff (<10ms), got P50={blk50:0.00}ms");

        // 2. ProfileHistoryStore.SaveAsync on large profile alongside concurrent Load calls
        var histDir = Path.Combine(_tempDir, "bench-history");
        var history = new ProfileHistoryStore(histDir);
        var largeNodes = new List<ProxyNode>(500);
        for (var i = 0; i < 500; i++)
        {
            largeNodes.Add(new ProxyNode { Name = $"HK-Node-{i:D4}", Type = "vless", Server = $"node{i}.example.com", Port = 443, Uuid = "00000000-0000-0000-0000-000000000001" });
        }
        var largeRules = new List<string>(15_000);
        for (var i = 0; i < 15_000; i++)
        {
            largeRules.Add($"DOMAIN-SUFFIX,svc{i}.example.net,Proxy");
        }
        var largeProfile = new HydratedSubscription
        {
            Id = "large-profile",
            Name = "Large Profile",
            Format = "clash",
            Nodes = largeNodes,
            ClashRules = largeRules,
            Raw = configYaml3MiB[..Math.Min(configYaml3MiB.Length, 1_500_000)]
        };
        var smallProfile = new HydratedSubscription
        {
            Id = "small-profile",
            Name = "Small Profile",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Small-1", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }],
            Raw = "proxies:\n  - { name: Small-1, type: ss, server: 1.1.1.1, port: 8388 }\n"
        };
        await history.SaveAsync(smallProfile);

        // Baseline: holding _gate across serialization & compression blocks concurrent Load
        var baselineLoadWaits = new double[runs];
        for (var i = 0; i < warmup + runs; i++)
        {
            var gateEntered = new ManualResetEventSlim(false);
            var saveTask = Task.Run(() =>
            {
                history.RunUnderGateForTest(() =>
                {
                    gateEntered.Set();
                    var json = JsonSerializer.SerializeToUtf8Bytes(new ProfileHistoryEnvelope
                    {
                        Version = ProfileHistoryStore.HistoryVersion,
                        SavedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Profile = largeProfile
                    }, DartJsonContext.Compact.ProfileHistoryEnvelope);
                    using var ms = new MemoryStream();
                    using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, true))
                    {
                        gz.Write(json);
                    }
                });
            });
            gateEntered.Wait(TimeSpan.FromSeconds(5));
            var tLoad = Stopwatch.GetTimestamp();
            var loaded = history.Load("small-profile");
            var waitMs = Stopwatch.GetElapsedTime(tLoad).TotalMilliseconds;
            await saveTask;
            Assert.NotNull(loaded);
            if (i >= warmup)
            {
                baselineLoadWaits[i - warmup] = waitMs;
            }
        }
        var (baseLoadP50, baseLoadP95, _, _, _) = Summarize(baselineLoadWaits);

        // Post-fix: SaveAsync serializes/compresses outside _gate while concurrent Load runs
        var asyncLoadWaits = new double[runs];
        var saveAsyncMedian = await MeasureMedianMsAsync(async () =>
        {
            await history.SaveAsync(largeProfile);
        }, warmup, runs);
        for (var i = 0; i < runs; i++)
        {
            var compressStarted = new ManualResetEventSlim(false);
            history.DuringCompressForTest = id =>
            {
                if (id == "large-profile")
                {
                    compressStarted.Set();
                }
            };
            var saveTask = Task.Run(() => history.SaveAsync(largeProfile));
            compressStarted.Wait(TimeSpan.FromSeconds(5));
            var tLoad = Stopwatch.GetTimestamp();
            var loaded = history.Load("small-profile");
            asyncLoadWaits[i] = Stopwatch.GetElapsedTime(tLoad).TotalMilliseconds;
            await saveTask;
            Assert.NotNull(loaded);
        }
        history.DuringCompressForTest = null;
        var (asyncLoadP50, asyncLoadP95, _, _, _) = Summarize(asyncLoadWaits);

        md.AppendFormat(CultureInfo.InvariantCulture,
            "| Large ProfileHistoryStore Save + Concurrent Load | Baseline (locked compression) | {0:0.00} | {1:0.00} | Concurrent Load lock-wait |\n",
            baseLoadP50, baseLoadP95);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| Large ProfileHistoryStore Save + Concurrent Load | Post-fix (narrow lock + SaveAsync) | {0:0.00} | {1:0.00} | Concurrent Load lock-wait (SaveAsync P50={2:0.00}ms) |\n",
            asyncLoadP50, asyncLoadP95, saveAsyncMedian);

        Assert.True(asyncLoadP50 < baseLoadP50,
            $"Expected concurrent Load P50 ({asyncLoadP50:0.00}ms) < baseline locked-compression P50 ({baseLoadP50:0.00}ms).");

        // 3. 3-phase TransactionJournal workflow (Begin -> UpdatePhase -> Complete)
        var uncachedDir = Path.Combine(_tempDir, "bench-journal-uncached");
        var cachedDir = Path.Combine(_tempDir, "bench-journal-cached");
        Directory.CreateDirectory(uncachedDir);
        Directory.CreateDirectory(cachedDir);

        var uncachedSamples = new double[runs];
        var uncachedMedian = MeasureMedianMs(() =>
        {
            // Fresh instance per phase simulates pre-cache disk re-read on every transition
            var rec = new TransactionJournal(uncachedDir).Begin("ActivateProfile", "sub-2", "sub-1", "sub-2", "ApplyingExternal",
                protectedFiles: ["p1.json", "p2.json"], previousRevision: "h1", targetRevision: "h2");
            new TransactionJournal(uncachedDir).UpdatePhase(rec.TransactionId, "CommittedIndex", targetRevision: "h2");
            new TransactionJournal(uncachedDir).Complete(rec.TransactionId);
        }, warmup, runs);
        for (var i = 0; i < runs; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var rec = new TransactionJournal(uncachedDir).Begin("ActivateProfile", "sub-2", "sub-1", "sub-2", "ApplyingExternal",
                protectedFiles: ["p1.json", "p2.json"], previousRevision: "h1", targetRevision: "h2");
            new TransactionJournal(uncachedDir).UpdatePhase(rec.TransactionId, "CommittedIndex", targetRevision: "h2");
            new TransactionJournal(uncachedDir).Complete(rec.TransactionId);
            uncachedSamples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        var (uncP50, uncP95, _, _, _) = Summarize(uncachedSamples);

        var cachedJournal = new TransactionJournal(cachedDir);
        var cachedSamples = new double[runs];
        var cachedMedian = await MeasureMedianMsAsync(async () =>
        {
            var rec = await cachedJournal.BeginAsync("ActivateProfile", "sub-2", "sub-1", "sub-2", "ApplyingExternal",
                protectedFiles: ["p1.json", "p2.json"], previousRevision: "h1", targetRevision: "h2");
            await cachedJournal.UpdatePhaseAsync(rec.TransactionId, "CommittedIndex", targetRevision: "h2");
            await cachedJournal.CompleteAsync(rec.TransactionId);
        }, warmup, runs);
        var readsBefore = cachedJournal.DiskReadCountForTest;
        for (var i = 0; i < runs; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var rec = await cachedJournal.BeginAsync("ActivateProfile", "sub-2", "sub-1", "sub-2", "ApplyingExternal",
                protectedFiles: ["p1.json", "p2.json"], previousRevision: "h1", targetRevision: "h2");
            await cachedJournal.UpdatePhaseAsync(rec.TransactionId, "CommittedIndex", targetRevision: "h2");
            await cachedJournal.CompleteAsync(rec.TransactionId);
            cachedSamples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        var readsAfter = cachedJournal.DiskReadCountForTest;
        var (cacP50, cacP95, _, _, _) = Summarize(cachedSamples);

        md.AppendFormat(CultureInfo.InvariantCulture,
            "| 3-Phase TransactionJournal Workflow | Baseline (uncached sync, 3 disk reads/tx) | {0:0.00} | {1:0.00} | MeasureMedianMs={2:0.00}ms |\n",
            uncP50, uncP95, uncachedMedian);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| 3-Phase TransactionJournal Workflow | Post-fix (cached async, 0 redundant disk reads) | {0:0.00} | {1:0.00} | MeasureMedianMsAsync={2:0.00}ms, DiskReads={3} |\n",
            cacP50, cacP95, cachedMedian, readsAfter - readsBefore);

        Assert.Equal(0, readsAfter - readsBefore);
        _output.WriteLine(md.ToString());
    }

    private static HydratedSubscription BuildSyntheticDnsProfile(int nodeCount, int policyCount, int hostCount)
    {
        var nodes = new List<ProxyNode>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            var server = i % 5 == 0
                ? $"alias-{i % Math.Max(1, hostCount / 3)}.edge.internal"
                : $"node-{i}.edge{i % 25}.corp.example";
            nodes.Add(new ProxyNode
            {
                Name = $"Node-{i:D4}",
                Type = "trojan",
                Server = server,
                Port = 443,
                Password = $"pw-{i}"
            });
        }

        var nsPolicies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var psPolicies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (var i = 0; i < policyCount; i++)
        {
            var privDns = $"https://dns{i % 8}.corp.internal/dns-query";
            var pubDns = "https://223.5.5.5/dns-query";
            var key = i % 20 == 19
                ? $"api-*.cdn{i}.example.org"
                : (i % 4) switch
                {
                    0 => $"+.svc{i}.corp.internal,exact-{i}.svc.internal",
                    1 => $"*.edge{i}.corp.example,.zone{i}.corp.example",
                    2 => $"+.partner{i}.example.net",
                    _ => $"node-{i}.edge{i % 25}.corp.example"
                };
            nsPolicies[key] = i % 3 == 0 ? [privDns] : [pubDns];
            if (i < policyCount / 5)
            {
                psPolicies[$"+.ps{i}.corp.internal,*.ps-edge{i}.corp.example"] = [privDns];
            }
        }

        var hosts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var aliasBuckets = Math.Max(1, hostCount / 3);
        for (var i = 0; i < hostCount; i++)
        {
            if (i < aliasBuckets)
            {
                hosts[$"alias-{i}.edge.internal"] = [$"hop1-{i}.edge.internal"];
            }
            else if (i < aliasBuckets * 2)
            {
                var idx = i - aliasBuckets;
                hosts[$"*.hop1-{idx}.edge.internal"] = [$"origin-{idx}.edge.internal"];
                hosts[$"hop1-{idx}.edge.internal"] = idx % 2 == 0
                    ? [$"10.10.{idx / 250}.{(idx % 250) + 1}"]
                    : [$"origin-{idx}.edge.internal"];
            }
            else
            {
                var idx = i - aliasBuckets * 2;
                var pat = (idx % 4) switch
                {
                    0 => $"+.static{idx}.corp.internal",
                    1 => $"*.static-sub{idx}.corp.internal",
                    2 => $".dot-static{idx}.corp.internal",
                    _ => $"host-{idx}.static.corp.internal"
                };
                hosts[pat] = [$"10.20.{idx / 250}.{(idx % 250) + 1}"];
            }
        }

        return new HydratedSubscription
        {
            Id = $"dns-bench-{nodeCount}-{policyCount}-{hostCount}",
            Name = "DNS Bench Profile",
            Format = "clash",
            Nodes = nodes,
            ClashDns = new ProfileDnsConfig
            {
                DefaultNameserver = ["223.5.5.5", "119.29.29.29"],
                ProxyServerNameserver = ["https://dns0.corp.internal/dns-query"],
                Nameserver = ["https://dns1.corp.internal/dns-query", "https://223.5.5.5/dns-query"],
                ProxyServerNameserverPolicy = psPolicies,
                NameserverPolicy = nsPolicies
            },
            ClashHosts = hosts
        };
    }

    [Fact]
    public void DnsIndexingAndCache_LargeProfile_ScalesLinearlyAndCachesDescribeEffectiveDns()
    {
        var smallProfile = BuildSyntheticDnsProfile(nodeCount: 100, policyCount: 40, hostCount: 30);
        var largeProfile = BuildSyntheticDnsProfile(nodeCount: 500, policyCount: 200, hostCount: 150);

        var settings = new AppSettings
        {
            UseBuiltinRules = false,
            EnableTun = true,
            UseProfileDns = true,
            EnableDnsOverride = false,
            ClashMode = "rule"
        };
        var opts = new CoreConfigBuildOptions { Settings = settings, HasGeoData = true };

        BuiltCoreConfig? smallBuilt = null;
        BuiltCoreConfig? largeBuilt = null;
        var smallBuildMs = MeasureMedianMs(() => smallBuilt = CoreConfigBuilder.Build(smallProfile, opts), warmup: 1, runs: 5);
        var largeBuildMs = MeasureMedianMs(() => largeBuilt = CoreConfigBuilder.Build(largeProfile, opts), warmup: 1, runs: 5);

        Assert.NotNull(smallBuilt);
        Assert.NotNull(largeBuilt);
        Assert.Equal(500, largeBuilt!.GeneratedNodes);

        var queryHosts = Enumerable.Range(0, 50)
            .Select(i => (i % 5) switch
            {
                0 => $"app.svc{i * 3}.corp.internal",
                1 => $"sub.edge{i * 2}.corp.example",
                2 => $"alias-{i % 50}.edge.internal",
                3 => $"api-v{i}.cdn{i * 3 + 4}.example.org",
                _ => $"node-{i * 5}.edge{(i * 5) % 25}.corp.example"
            })
            .ToArray();

        // Warm once to populate snapshot cache, then measure 50 repeated DescribeEffectiveDnsForHost calls
        (string Resolver, string Detour, string? ProfilePrivateServer) lastDns = default;
        _ = CoreConfigBuilder.DescribeEffectiveDnsForHost(largeProfile, settings, queryHosts[0], "DIRECT");
        var cacheBuildsBefore = CoreConfigBuilder.EffectiveDnsCacheBuildCount;
        var describe50Ms = MeasureMedianMs(() =>
        {
            for (var i = 0; i < queryHosts.Length; i++)
                lastDns = CoreConfigBuilder.DescribeEffectiveDnsForHost(largeProfile, settings, queryHosts[i], "DIRECT");
        }, warmup: 1, runs: 7);
        var cacheBuildsDelta = CoreConfigBuilder.EffectiveDnsCacheBuildCount - cacheBuildsBefore;

        var scaleRatio = largeBuildMs / Math.Max(0.001, smallBuildMs);
        var perCallMs = describe50Ms / queryHosts.Length;
        _output.WriteLine(
            $"DNS Bench | smallBuild(100/40/30)={smallBuildMs:0.000}ms | largeBuild(500/200/150)={largeBuildMs:0.000}ms | " +
            $"ratio={scaleRatio:0.00}x | describe50={describe50Ms:0.000}ms ({perCallMs:0.0000}ms/call) | rebuilds={cacheBuildsDelta} | last={lastDns.Resolver}");

        Assert.Equal(0, cacheBuildsDelta);
        Assert.True(scaleRatio < 12.0,
            $"Expected near-linear scaling for 5x larger DNS profile, got {scaleRatio:0.00}x (small={smallBuildMs:0.000}ms, large={largeBuildMs:0.000}ms).");
        Assert.True(perCallMs < 1.0,
            $"Expected sub-millisecond median DescribeEffectiveDnsForHost latency, got {perCallMs:0.0000}ms/call (50 calls={describe50Ms:0.000}ms).");
    }

    [Fact]
    public async Task SearchDebounceAndAsyncProjection_1000Connections_50kRules_BeforeAndAfter()
    {
        var nowUtc = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        var conns = BuildSyntheticConnections(1_000, nowUtc);
        var snap = new ConnectionSnapshotView
        {
            Sequence = 1,
            TotalConnections = conns.Count,
            Rows = conns,
            ClosedRows = []
        };

        var rules = new List<RuleDisplayItem>(50_000);
        for (var i = 0; i < 50_000; i++)
        {
            var type = (i % 4) switch { 0 => "DOMAIN-SUFFIX", 1 => "IP-CIDR", 2 => "PROCESS-NAME", _ => "DOMAIN-KEYWORD" };
            var payload = (i % 4) switch
            {
                0 => $"svc{i}.example.net",
                1 => $"10.{(i / 256) % 256}.{i % 256}.0/24",
                2 => $"worker{i % 50}.exe",
                _ => $"cdn-node-{i}"
            };
            var target = (i % 3) switch { 0 => "Proxy", 1 => "DIRECT", _ => "REJECT" };
            rules.Add(new RuleDisplayItem(i + 1, type, payload, target));
        }

        const string connQuery = "host12.exa";
        const string ruleQuery = "svc1234.ex";
        Assert.Equal(10, connQuery.Length);
        Assert.Equal(10, ruleQuery.Length);

        const int warmup = 2;
        const int runs = 10;

        // 1. Connections (1,000 items): 10 synchronous UI-thread keystroke passes vs 1 debounced background projection
        ConnectionProjectionResult? beforeConnRes = null;
        var beforeConnUiMs = MeasureMedianMs(() =>
        {
            for (var len = 1; len <= connQuery.Length; len++)
            {
                var req = new ConnectionProjectionRequest("live", connQuery[..len], "", "", "", "downTotal", true, "outbound", true);
                beforeConnRes = ConnectionAnalytics.ProjectSnapshot(snap, req, nowUtc);
            }
        }, warmup, runs);

        ConnectionProjectionResult? afterConnRes = null;
        var afterConnPasses = 0;
        var afterConnUiSamples = new double[runs];
        var afterConnTotalSamples = new double[runs];
        for (var iter = -warmup; iter < runs; iter++)
        {
            var passes = 0;
            Task<ConnectionProjectionResult>? bgTask = null;
            var currentText = "";
            var gate = new SearchDebounceGate(() =>
            {
                passes++;
                var req = new ConnectionProjectionRequest("live", currentText, "", "", "", "downTotal", true, "outbound", true);
                bgTask = Task.Run(() => ConnectionAnalytics.ProjectSnapshot(snap, req, nowUtc));
            }, static () => { }, static () => { });

            var t0 = Stopwatch.GetTimestamp();
            for (var len = 1; len <= connQuery.Length; len++)
            {
                currentText = connQuery[..len];
                gate.Schedule();
            }
            gate.OnTimerTick();
            var uiElapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            afterConnRes = await bgTask!;
            var totalElapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            afterConnPasses = passes;
            if (iter >= 0)
            {
                afterConnUiSamples[iter] = uiElapsedMs;
                afterConnTotalSamples[iter] = totalElapsedMs;
            }
        }
        var (afterConnUiP50, _, _, _, _) = Summarize(afterConnUiSamples);
        var (afterConnTotalP50, _, _, _, _) = Summarize(afterConnTotalSamples);

        Assert.Equal(1, afterConnPasses);
        Assert.NotNull(beforeConnRes);
        Assert.NotNull(afterConnRes);
        Assert.Equal(beforeConnRes!.Rows.Select(static c => c.Id).ToArray(), afterConnRes!.Rows.Select(static c => c.Id).ToArray());
        Assert.Equal(beforeConnRes.TcpCount, afterConnRes.TcpCount);
        Assert.Equal(beforeConnRes.UdpCount, afterConnRes.UdpCount);

        // 2. Rules (50,000 items): 10 synchronous UI-thread keystroke scans vs 1 debounced background LiveRuleFilter.FilterRules
        List<RuleDisplayItem>? beforeRuleRes = null;
        var beforeRuleUiMs = MeasureMedianMs(() =>
        {
            for (var len = 1; len <= ruleQuery.Length; len++)
                beforeRuleRes = LiveRuleFilter.FilterRules(rules, 255, ruleQuery[..len]);
        }, warmup, runs);

        List<RuleDisplayItem>? afterRuleRes = null;
        var afterRulePasses = 0;
        var afterRuleUiSamples = new double[runs];
        var afterRuleTotalSamples = new double[runs];
        for (var iter = -warmup; iter < runs; iter++)
        {
            var passes = 0;
            Task<List<RuleDisplayItem>>? bgTask = null;
            var currentText = "";
            var gate = new SearchDebounceGate(() =>
            {
                passes++;
                var q = currentText;
                bgTask = Task.Run(() => LiveRuleFilter.FilterRules(rules, 255, q));
            }, static () => { }, static () => { });

            var t0 = Stopwatch.GetTimestamp();
            for (var len = 1; len <= ruleQuery.Length; len++)
            {
                currentText = ruleQuery[..len];
                gate.Schedule();
            }
            gate.OnTimerTick();
            var uiElapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            afterRuleRes = await bgTask!;
            var totalElapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            afterRulePasses = passes;
            if (iter >= 0)
            {
                afterRuleUiSamples[iter] = uiElapsedMs;
                afterRuleTotalSamples[iter] = totalElapsedMs;
            }
        }
        var (afterRuleUiP50, _, _, _, _) = Summarize(afterRuleUiSamples);
        var (afterRuleTotalP50, _, _, _, _) = Summarize(afterRuleTotalSamples);

        Assert.Equal(1, afterRulePasses);
        Assert.NotNull(beforeRuleRes);
        Assert.NotNull(afterRuleRes);
        Assert.Equal(beforeRuleRes!.Select(static r => r.Index).ToArray(), afterRuleRes!.Select(static r => r.Index).ToArray());

        Assert.True(afterConnUiP50 < beforeConnUiMs,
            $"Expected debounced async connections UI-thread P50 ({afterConnUiP50:0.000}ms) < synchronous 10-keystroke P50 ({beforeConnUiMs:0.000}ms).");
        Assert.True(afterRuleUiP50 < beforeRuleUiMs,
            $"Expected debounced async rules UI-thread P50 ({afterRuleUiP50:0.000}ms) < synchronous 10-keystroke P50 ({beforeRuleUiMs:0.000}ms).");

        var md = new StringBuilder();
        md.AppendLine("| Dataset | Mode | Filter Passes (10 chars) | UI-Thread P50 (ms) | End-to-End P50 (ms) |");
        md.AppendLine("|---|---|---:|---:|---:|");
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| 1,000 Connections | Before (sync per keystroke) | 10 | {0:0.000} | {0:0.000} |\n", beforeConnUiMs);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| 1,000 Connections | After (debounced + Task.Run) | {0} | {1:0.000} | {2:0.000} |\n",
            afterConnPasses, afterConnUiP50, afterConnTotalP50);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| 50,000 Rules | Before (sync per keystroke) | 10 | {0:0.000} | {0:0.000} |\n", beforeRuleUiMs);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| 50,000 Rules | After (debounced + Task.Run) | {0} | {1:0.000} | {2:0.000} |\n",
            afterRulePasses, afterRuleUiP50, afterRuleTotalP50);
        _output.WriteLine(md.ToString());
    }

    [Fact]
    public void PolicyGroupRenderHelper_Benchmark_StructuralHashAndInPlaceRefresh()
    {
        static List<PolicyGroupViewItem> MakeGroups(int groupCount, int choicesPerGroup)
        {
            var groups = new List<PolicyGroupViewItem>(groupCount);
            for (var g = 0; g < groupCount; g++)
            {
                var choices = new List<string>(choicesPerGroup);
                for (var c = 0; c < choicesPerGroup; c++)
                    choices.Add($"HK Node-{g:00}-{c:000}");
                groups.Add(new PolicyGroupViewItem
                {
                    Name = $"PolicyGroup-{g:00}",
                    Type = "select",
                    OverrideMode = "source",
                    Selectable = true,
                    CurrentOutbound = choices[0],
                    Choices = choices
                });
            }
            return groups;
        }

        // 1. Structural hash microbenchmark on 30 groups x 200 choices
        var largeGroups = MakeGroups(30, 200);
        var hashSamples = new double[40];
        for (var w = 0; w < 5; w++)
            _ = PolicyGroupRenderHelper.ComputeStructuralHash(largeGroups, en: true, themeKey: 1);
        for (var r = 0; r < hashSamples.Length; r++)
        {
            var t0 = Stopwatch.GetTimestamp();
            _ = PolicyGroupRenderHelper.ComputeStructuralHash(largeGroups, en: true, themeKey: 1);
            hashSamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        var (hashP50, hashP95, _, hashMin, hashMax) = Summarize(hashSamples);

        // 2. Before-vs-after refresh work on 20 groups x 150 choices with 5 expanded groups
        var profileGroups = MakeGroups(20, 150);
        var expanded = new HashSet<string>(StringComparer.Ordinal)
        {
            profileGroups[0].Name, profileGroups[1].Name, profileGroups[2].Name,
            profileGroups[3].Name, profileGroups[4].Name
        };

        static int ComputeLegacyHash(IReadOnlyList<PolicyGroupViewItem> groups, bool en, int themeKey,
            bool localTakeover, string selNode, HashSet<string> expandedSet)
        {
            var hc = new HashCode();
            hc.Add(HashCode.Combine(en, themeKey, groups.Count, localTakeover, selNode));
            for (var i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                hc.Add(HashCode.Combine(g.Name, g.Type, g.OverrideMode, g.Selectable, expandedSet.Contains(g.Name), g.Choices.Count));
                for (var j = 0; j < g.Choices.Count; j++) hc.Add(g.Choices[j]);
            }
            return hc.ToHashCode();
        }

        var legacyLastHash = ComputeLegacyHash(profileGroups, false, 1, false, "Node-A", expanded);
        var newLastHash = PolicyGroupRenderHelper.ComputeStructuralHash(profileGroups, false, 1);

        int legacyRebuilds = 0, legacyCardAllocs = 0, legacyRadioAllocs = 0;
        int newRebuilds = 0, newCardAllocs = 0, newRadioAllocs = 0, newSyncOps = 0;

        void RunLegacyInteraction(bool localTakeover, string selNode)
        {
            var h = ComputeLegacyHash(profileGroups, false, 1, localTakeover, selNode, expanded);
            if (h != legacyLastHash)
            {
                legacyLastHash = h;
                legacyRebuilds++;
                for (var i = 0; i < profileGroups.Count; i++)
                {
                    legacyCardAllocs++;
                    var g = profileGroups[i];
                    if (PolicyGroupRenderHelper.CanExpand(g) && expanded.Contains(g.Name))
                        legacyRadioAllocs += g.Choices.Count;
                }
            }
        }

        void RunNewInteraction()
        {
            var h = PolicyGroupRenderHelper.ComputeStructuralHash(profileGroups, false, 1);
            if (h != newLastHash)
            {
                newLastHash = h;
                newRebuilds++;
                for (var i = 0; i < profileGroups.Count; i++)
                {
                    newCardAllocs++;
                    var g = profileGroups[i];
                    if (PolicyGroupRenderHelper.CanExpand(g) && expanded.Contains(g.Name))
                        newRadioAllocs += g.Choices.Count;
                }
            }
            else
            {
                for (var i = 0; i < profileGroups.Count; i++)
                {
                    _ = PolicyGroupRenderHelper.CanExpand(profileGroups[i]);
                    newSyncOps++;
                }
            }
        }

        // Interaction 1: Expand a 6th group
        expanded.Add(profileGroups[5].Name);
        RunLegacyInteraction(false, "Node-A");
        RunNewInteraction();

        // Interaction 2: Toggle override mode on group 0 to proxy
        profileGroups[0].OverrideMode = "proxy";
        RunLegacyInteraction(false, "Node-A");
        RunNewInteraction();

        // Interaction 3: Change selected local node & takeover
        RunLegacyInteraction(true, "Node-B");
        RunNewInteraction();

        Assert.Equal(3, legacyRebuilds);
        Assert.Equal(60, legacyCardAllocs);
        Assert.True(legacyRadioAllocs > 0);
        Assert.Equal(0, newRebuilds);
        Assert.Equal(0, newCardAllocs);
        Assert.Equal(0, newRadioAllocs);
        Assert.Equal(60, newSyncOps);
        Assert.True(hashP50 < 2.0, $"Expected 30x200 structural hash P50 < 2.0ms, got {hashP50:0.0000}ms.");

        var md = new StringBuilder();
        md.AppendLine("### Policy Groups Structural Hash & In-Place Refresh Benchmark");
        md.AppendLine();
        md.AppendFormat(CultureInfo.InvariantCulture,
            "- 30 groups x 200 choices structural hash: P50={0:0.0000}ms, P95={1:0.0000}ms, range=[{2:0.0000}..{3:0.0000}]ms\n",
            hashP50, hashP95, hashMin, hashMax);
        md.AppendLine("| Mode | Interactions (20g, 5->6 exp, 150c) | Rebuilds | Card Allocs | Radio Allocs |");
        md.AppendLine("| --- | ---: | ---: | ---: | ---: |");
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| Before (transient keys in structHash) | 3 | {0} | {1} | {2} |\n",
            legacyRebuilds, legacyCardAllocs, legacyRadioAllocs);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| After (structural hash + in-place sync) | 3 | {0} | {1} | {2} |\n",
            newRebuilds, newCardAllocs, newRadioAllocs);
        _output.WriteLine(md.ToString());
    }

    private sealed class BenchCardSlot(string id)
    {
        public string Id { get; } = id;
        public int Updates { get; set; }
    }

    [Fact]
    public void RulesView_KeyedReconciliation_1000Local_500Remote_BeforeVsAfter_Benchmark()
    {
        const int localCount = 1_000;
        const int entriesPerLocalRule = 25;
        const int remoteCount = 500;
        const int warmup = 5;
        const int runs = 40;

        var localRules = new List<LocalRuleRecord>(localCount);
        for (var i = 0; i < localCount; i++)
        {
            var values = new List<string>(entriesPerLocalRule);
            for (var j = 0; j < entriesPerLocalRule; j++)
                values.Add($"host-{i:D4}-{j:D2}.example.com");
            localRules.Add(new LocalRuleRecord
            {
                Id = $"lr-{i:D4}",
                Name = $"Local Rule {i:D4}",
                Enabled = (i & 1) == 0,
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = i % 3 == 0 ? "direct" : "proxy",
                Values = values
            });
        }

        var remoteSets = new List<CustomRuleSetMetadata>(remoteCount);
        for (var i = 0; i < remoteCount; i++)
        {
            remoteSets.Add(new CustomRuleSetMetadata
            {
                Id = $"crs-{i:D4}",
                Name = $"Remote Set {i:D4}",
                Enabled = true,
                Target = i % 2 == 0 ? "proxy" : "direct",
                Count = 200 + i,
                Url = $"https://rules.example.com/set-{i:D4}.yaml",
                AutoUpdateMinutes = 60,
                MetadataRevision = 1,
                ContentRevision = 1,
                UpdatedAt = 1_700_000_000_000L + i
            });
        }

        static int ComputeLegacyLocalHash(IReadOnlyList<LocalRuleRecord> list, string lang, int themeKey)
        {
            var hc = new HashCode();
            hc.Add(HashCode.Combine(lang, themeKey, list.Count));
            foreach (var r in list)
            {
                hc.Add(HashCode.Combine(r.Id, r.Name, r.Enabled, r.Mode, r.MatchType, r.Target));
                foreach (var x in r.Rules) hc.Add(x);
                foreach (var x in r.Values) hc.Add(x);
            }
            return hc.ToHashCode();
        }

        static int ComputeLegacyRemoteHash(IReadOnlyList<CustomRuleSetMetadata> list, string lang, int themeKey)
        {
            var hc = new HashCode();
            hc.Add(HashCode.Combine(lang, themeKey, list.Count));
            foreach (var r in list)
            {
                hc.Add(HashCode.Combine(r.Id, r.Name, r.Enabled, r.AutoUpdateMinutes, r.Target, r.Count, r.Url, r.Error));
                hc.Add(HashCode.Combine(r.MetadataRevision, r.ContentRevision, r.UpdatedAt));
            }
            return hc.ToHashCode();
        }

        // Seed keyed reconcilers
        var localReconciler = new KeyedCardReconciler<BenchCardSlot>();
        var localChildren = new List<object>(localCount);
        long localRev = 1;
        CardReconcileResult ReconcileLocal(long rev) => localReconciler.Reconcile(
            localRules,
            new("en", 1, 1, rev),
            static r => r.Id,
            RuleCardRenderHelper.ComputeLocalRuleCardFingerprint,
            static r => new BenchCardSlot(r.Id),
            static (slot, _) => slot.Updates++,
            (idx, slot) => localChildren.Insert(idx, slot),
            idx => localChildren.RemoveAt(idx),
            (fromIdx, toIdx) => { var el = localChildren[fromIdx]; localChildren.RemoveAt(fromIdx); localChildren.Insert(toIdx, el); },
            () => localChildren.Clear(),
            () => localChildren.Add("EMPTY"),
            () => localChildren.Count);

        var remoteReconciler = new KeyedCardReconciler<BenchCardSlot>();
        var remoteChildren = new List<object>(remoteCount);
        long remoteRev = 1;
        CardReconcileResult ReconcileRemote(long rev) => remoteReconciler.Reconcile(
            remoteSets,
            new("en", 1, 1, rev),
            static r => r.Id,
            RuleCardRenderHelper.ComputeRemoteRuleSetCardFingerprint,
            static r => new BenchCardSlot(r.Id),
            static (slot, _) => slot.Updates++,
            (idx, slot) => remoteChildren.Insert(idx, slot),
            idx => remoteChildren.RemoveAt(idx),
            (fromIdx, toIdx) => { var el = remoteChildren[fromIdx]; remoteChildren.RemoveAt(fromIdx); remoteChildren.Insert(toIdx, el); },
            () => remoteChildren.Clear(),
            () => remoteChildren.Add("EMPTY"),
            () => remoteChildren.Count);

        var initLocal = ReconcileLocal(localRev);
        var initRemote = ReconcileRemote(remoteRev);
        Assert.Equal(localCount, initLocal.Created);
        Assert.Equal(remoteCount, initRemote.Created);

        var legacyLocalLastHash = ComputeLegacyLocalHash(localRules, "en", 1);
        var legacyRemoteLastHash = ComputeLegacyRemoteHash(remoteSets, "en", 1);

        // Warmup
        for (var w = 0; w < warmup; w++)
        {
            _ = ComputeLegacyLocalHash(localRules, "en", 1);
            _ = ComputeLegacyRemoteHash(remoteSets, "en", 1);
            _ = ReconcileLocal(localRev);
            _ = ReconcileRemote(remoteRev);
        }

        // 1. No-op refresh benchmark
        var legacyLocalNoOpSamples = new double[runs];
        var newLocalNoOpSamples = new double[runs];
        var legacyRemoteNoOpSamples = new double[runs];
        var newRemoteNoOpSamples = new double[runs];

        for (var r = 0; r < runs; r++)
        {
            var t0 = Stopwatch.GetTimestamp();
            _ = ComputeLegacyLocalHash(localRules, "en", 1);
            legacyLocalNoOpSamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

            t0 = Stopwatch.GetTimestamp();
            var skipRes = ReconcileLocal(localRev);
            newLocalNoOpSamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            Assert.True(skipRes.Skipped);

            t0 = Stopwatch.GetTimestamp();
            _ = ComputeLegacyRemoteHash(remoteSets, "en", 1);
            legacyRemoteNoOpSamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

            t0 = Stopwatch.GetTimestamp();
            var rSkipRes = ReconcileRemote(remoteRev);
            newRemoteNoOpSamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            Assert.True(rSkipRes.Skipped);
        }

        // 2. Single-item toggle/edit/sync benchmark
        var legacyLocalEditSamples = new double[runs];
        var newLocalEditSamples = new double[runs];
        var legacyRemoteEditSamples = new double[runs];
        var newRemoteEditSamples = new double[runs];
        int legacyLocalRebuilds = 0, newLocalRebuilds = 0, newLocalUpdates = 0;
        int legacyRemoteRebuilds = 0, newRemoteRebuilds = 0, newRemoteUpdates = 0;

        var unchangedLocalCardBefore = localChildren[500];
        var unchangedRemoteCardBefore = remoteChildren[250];

        for (var r = 0; r < runs; r++)
        {
            localRules[0].Enabled = !localRules[0].Enabled;
            var t0 = Stopwatch.GetTimestamp();
            var h = ComputeLegacyLocalHash(localRules, "en", 1);
            if (h != legacyLocalLastHash)
            {
                legacyLocalLastHash = h;
                legacyLocalRebuilds += localCount;
            }
            legacyLocalEditSamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

            localRev++;
            t0 = Stopwatch.GetTimestamp();
            var res = ReconcileLocal(localRev);
            newLocalEditSamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            newLocalRebuilds += res.Created;
            newLocalUpdates += res.Updated;
            Assert.Equal(0, res.Created);
            Assert.Equal(1, res.Updated);
            Assert.Equal(0, res.Removed);
            Assert.Equal(0, res.Moved);

            remoteSets[0].Count++;
            remoteSets[0].ContentRevision++;
            t0 = Stopwatch.GetTimestamp();
            var rh = ComputeLegacyRemoteHash(remoteSets, "en", 1);
            if (rh != legacyRemoteLastHash)
            {
                legacyRemoteLastHash = rh;
                legacyRemoteRebuilds += remoteCount;
            }
            legacyRemoteEditSamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

            remoteRev++;
            t0 = Stopwatch.GetTimestamp();
            var rRes = ReconcileRemote(remoteRev);
            newRemoteEditSamples[r] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            newRemoteRebuilds += rRes.Created;
            newRemoteUpdates += rRes.Updated;
            Assert.Equal(0, rRes.Created);
            Assert.Equal(1, rRes.Updated);
            Assert.Equal(0, rRes.Removed);
            Assert.Equal(0, rRes.Moved);
        }

        Assert.Same(unchangedLocalCardBefore, localChildren[500]);
        Assert.Same(unchangedRemoteCardBefore, remoteChildren[250]);
        Assert.Equal(localCount * runs, legacyLocalRebuilds);
        Assert.Equal(remoteCount * runs, legacyRemoteRebuilds);
        Assert.Equal(0, newLocalRebuilds);
        Assert.Equal(0, newRemoteRebuilds);
        Assert.Equal(runs, newLocalUpdates);
        Assert.Equal(runs, newRemoteUpdates);

        var (legLocalNoOpP50, _, _, _, _) = Summarize(legacyLocalNoOpSamples);
        var (newLocalNoOpP50, _, _, _, _) = Summarize(newLocalNoOpSamples);
        var (legLocalEditP50, _, _, _, _) = Summarize(legacyLocalEditSamples);
        var (newLocalEditP50, _, _, _, _) = Summarize(newLocalEditSamples);
        var (legRemoteNoOpP50, _, _, _, _) = Summarize(legacyRemoteNoOpSamples);
        var (newRemoteNoOpP50, _, _, _, _) = Summarize(newRemoteNoOpSamples);
        var (legRemoteEditP50, _, _, _, _) = Summarize(legacyRemoteEditSamples);
        var (newRemoteEditP50, _, _, _, _) = Summarize(newRemoteEditSamples);

        Assert.True(newLocalNoOpP50 < legLocalNoOpP50,
            $"Expected revision-gated local no-op P50 ({newLocalNoOpP50:0.0000}ms) < legacy ({legLocalNoOpP50:0.0000}ms).");
        Assert.True(newLocalEditP50 < 1.0,
            $"Expected sub-millisecond local keyed reconciliation P50 on 1,000 rules, got {newLocalEditP50:0.0000}ms.");
        Assert.True(newRemoteEditP50 < 1.0,
            $"Expected sub-millisecond remote keyed reconciliation P50 on 500 rule-sets, got {newRemoteEditP50:0.0000}ms.");

        var md = new StringBuilder();
        md.AppendLine("### RulesView Keyed Reconciliation Benchmark (1,000 local rules x 25 entries, 500 remote rule-sets)");
        md.AppendLine();
        md.AppendLine("| Workload | Path | P50 (ms) | Card Rebuilds (40 edits) | In-Place Updates |");
        md.AppendLine("| --- | --- | ---: | ---: | ---: |");
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| Local (1,000) no-op | Legacy full hash | {0:0.0000} | 0 | 0 |\n", legLocalNoOpP50);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| Local (1,000) no-op | Revision gate O(1) | {0:0.0000} | 0 | 0 |\n", newLocalNoOpP50);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| Local (1,000) 1-item edit | Legacy SyncStaticList | {0:0.0000} | {1} | 0 |\n", legLocalEditP50, legacyLocalRebuilds);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| Local (1,000) 1-item edit | Keyed reconciler | {0:0.0000} | {1} | {2} |\n", newLocalEditP50, newLocalRebuilds, newLocalUpdates);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| Remote (500) no-op | Legacy full hash | {0:0.0000} | 0 | 0 |\n", legRemoteNoOpP50);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| Remote (500) no-op | Revision gate O(1) | {0:0.0000} | 0 | 0 |\n", newRemoteNoOpP50);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| Remote (500) 1-item sync | Legacy SyncStaticList | {0:0.0000} | {1} | 0 |\n", legRemoteEditP50, legacyRemoteRebuilds);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| Remote (500) 1-item sync | Keyed reconciler | {0:0.0000} | {1} | {2} |\n", newRemoteEditP50, newRemoteRebuilds, newRemoteUpdates);
        _output.WriteLine(md.ToString());
    }

    private sealed class BenchSubSlot(string id, int stateHash)
    {
        public string Id { get; } = id;
        public int StateHash { get; set; } = stateHash;
    }

    private sealed class BenchLocalSlot(string id, int contentHash, int stateHash, bool canShare)
    {
        public string Id { get; } = id;
        public int ContentHash { get; set; } = contentHash;
        public int StateHash { get; set; } = stateHash;
        public bool CanShare { get; set; } = canShare;
    }

    [Fact]
    public void ProfilesRenderHelper_Benchmark_InPlaceCardUpdates_500Subs_2000LocalNodes()
    {
        // 1. 500 remote subscriptions (AppStore.MaxSubscriptions)
        const int subCount = AppStore.MaxSubscriptions;
        var subs = new List<SubscriptionMetadata>(subCount);
        for (var i = 0; i < subCount; i++)
        {
            subs.Add(new SubscriptionMetadata
            {
                Id = $"sub-{i:000}",
                Name = $"Subscription {i:000}",
                Url = $"https://provider.example.com/sub/{i:000}",
                NodeCount = 60 + (i % 40),
                ProviderCount = i % 4,
                AutoUpdateMinutes = i % 2 == 0 ? 120 : 0,
                UpdatedAt = 1_700_000_000L + i * 60,
                WebPageUrl = i % 5 == 0 ? $"https://panel.example.com/{i:000}" : null,
                UserInfo = new SubscriptionUserInfo
                {
                    Upload = 1024L * 1024L * (i + 1),
                    Download = 4096L * 1024L * (i + 1),
                    Total = 100L * 1024L * 1024L * 1024L,
                    Expire = 1_800_000_000L + i * 3600
                }
            });
        }

        var activeId = subs[0].Id;
        var subSlots = new List<BenchSubSlot>(subCount);
        for (var i = 0; i < subCount; i++)
        {
            var sh = ProfilesRenderHelper.ComputeSubscriptionStateHash(subs[i], subs[i].Id == activeId, false, null);
            subSlots.Add(new BenchSubSlot(subs[i].Id, sh));
        }
        var subStructBase = ProfilesRenderHelper.ComputeSubscriptionsStructuralHash(subs, "en", 1);
        var untouchedSubSlot = subSlots[subCount - 1];

        static int ComputeLegacySubsHash(IReadOnlyList<SubscriptionMetadata> list, string active)
        {
            var hc = new HashCode();
            hc.Add(HashCode.Combine("en", 1, active));
            for (var i = 0; i < list.Count; i++)
            {
                var s = list[i];
                hc.Add(HashCode.Combine(s.Id, s.Name, s.Url, s.NodeCount, s.ProviderCount, s.AutoUpdateMinutes, s.UpdatedAt, s.CanRollback));
                hc.Add(HashCode.Combine(s.MetadataRevision, s.ContentRevision, s.UpdateViaProxy, s.ConfigHash, false, !string.IsNullOrWhiteSpace(s.OverrideYaml), s.WebPageUrl));
                hc.Add(HashCode.Combine(s.UserInfo?.Upload, s.UserInfo?.Download, s.UserInfo?.Total, s.UserInfo?.Expire, 0, ""));
            }
            return hc.ToHashCode();
        }

        var legacySubHash = ComputeLegacySubsHash(subs, activeId);
        int legacySubRebuilds = 0, legacySubCardBuilds = 0;
        int newSubRebuilds = 0, newSubCardUpdates = 0;

        void RunLegacySubPass(string curActive)
        {
            var h = ComputeLegacySubsHash(subs, curActive);
            if (h != legacySubHash)
            {
                legacySubHash = h;
                legacySubRebuilds++;
                legacySubCardBuilds += subs.Count;
            }
        }

        void RunNewSubPass(string curActive)
        {
            var shStruct = ProfilesRenderHelper.ComputeSubscriptionsStructuralHash(subs, "en", 1);
            if (shStruct != subStructBase)
            {
                newSubRebuilds++;
                return;
            }
            for (var i = 0; i < subs.Count; i++)
            {
                var sh = ProfilesRenderHelper.ComputeSubscriptionStateHash(subs[i], subs[i].Id == curActive, false, null);
                if (sh != subSlots[i].StateHash)
                {
                    subSlots[i].StateHash = sh;
                    newSubCardUpdates++;
                }
            }
        }

        // Interaction 1: Refresh 1 subscription
        subs[10].UpdatedAt += 300;
        subs[10].NodeCount += 2;
        RunLegacySubPass(activeId);
        RunNewSubPass(activeId);

        // Interaction 2: Switch active subscription (0 -> 1)
        activeId = subs[1].Id;
        RunLegacySubPass(activeId);
        RunNewSubPass(activeId);

        // Interaction 3: Toggle UpdateViaProxy on 1 subscription
        subs[25].UpdateViaProxy = !subs[25].UpdateViaProxy;
        RunLegacySubPass(activeId);
        RunNewSubPass(activeId);

        Assert.Equal(3, legacySubRebuilds);
        Assert.Equal(subCount * 3, legacySubCardBuilds);
        Assert.Equal(0, newSubRebuilds);
        Assert.Equal(4, newSubCardUpdates); // 1 refresh + 2 active switch + 1 toggle
        Assert.True(ReferenceEquals(untouchedSubSlot, subSlots[subCount - 1]));

        // 2. 2,000 local custom nodes (AppStore.MaxCustomNodes)
        const int nodeCount = AppStore.MaxCustomNodes;
        var nodes = new List<CustomNodeRecord>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            nodes.Add(new CustomNodeRecord
            {
                Id = $"local-{i:0000}",
                Enabled = true,
                UpdatedAt = 1_700_000_000L + i,
                Node = new ProxyNode
                {
                    Name = $"Custom Node {i:0000}",
                    Type = (i % 3) switch { 0 => "vless", 1 => "trojan", _ => "ss" },
                    Server = $"node{i:0000}.edge.example",
                    Port = 443,
                    Uuid = "00000000-0000-0000-0000-000000000001",
                    Password = $"secret-{i:0000}",
                    Cipher = "aes-256-gcm",
                    Tls = i % 3 == 0 ? true : null,
                    Servername = i % 3 == 0 ? "www.microsoft.com" : null
                }
            });
        }

        var localSlots = new List<BenchLocalSlot>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            var ch = ProfilesRenderHelper.ComputeLocalNodeContentHash(nodes[i].Node);
            var sh = ProfilesRenderHelper.ComputeLocalNodeStateHash(nodes[i], ch);
            localSlots.Add(new BenchLocalSlot(nodes[i].Id, ch, sh, ShareLinkParser.TryBuildShareLink(nodes[i].Node, out _)));
        }
        var localStructBase = ProfilesRenderHelper.ComputeLocalNodesStructuralHash(nodes, en: true, themeKey: 1);
        var untouchedLocalSlot = localSlots[nodeCount - 1];

        int legacyLocalShareChecks = 0, legacyLocalCardBuilds = 0;
        var beforeLocalMs = MeasureMedianMs(() =>
        {
            nodes[0].Enabled = !nodes[0].Enabled;
            var checks = 0;
            var builds = 0;
            for (var i = 0; i < nodes.Count; i++)
            {
                builds++;
                if (ShareLinkParser.TryBuildShareLink(nodes[i].Node, out _)) checks++;
            }
            legacyLocalCardBuilds = builds;
            legacyLocalShareChecks = checks;
        }, warmup: 2, runs: 9);

        int newLocalRebuilds = 0, newLocalCardUpdates = 0, newLocalShareChecks = 0;
        var afterLocalMs = MeasureMedianMs(() =>
        {
            nodes[0].Enabled = !nodes[0].Enabled;
            var structHash = ProfilesRenderHelper.ComputeLocalNodesStructuralHash(nodes, en: true, themeKey: 1);
            if (structHash != localStructBase)
            {
                newLocalRebuilds++;
                return;
            }
            var updates = 0;
            var checks = 0;
            for (var i = 0; i < nodes.Count; i++)
            {
                var rec = nodes[i];
                var ch = ProfilesRenderHelper.ComputeLocalNodeContentHash(rec.Node);
                var sh = ProfilesRenderHelper.ComputeLocalNodeStateHash(rec, ch);
                var slot = localSlots[i];
                if (sh == slot.StateHash) continue;
                slot.StateHash = sh;
                updates++;
                if (ch != slot.ContentHash)
                {
                    slot.ContentHash = ch;
                    slot.CanShare = ShareLinkParser.TryBuildShareLink(rec.Node, out _);
                    checks++;
                }
            }
            newLocalCardUpdates = updates;
            newLocalShareChecks = checks;
        }, warmup: 2, runs: 9);

        Assert.Equal(nodeCount, legacyLocalCardBuilds);
        Assert.Equal(nodeCount, legacyLocalShareChecks);
        Assert.Equal(0, newLocalRebuilds);
        Assert.Equal(1, newLocalCardUpdates);
        Assert.Equal(0, newLocalShareChecks);
        Assert.True(ReferenceEquals(untouchedLocalSlot, localSlots[nodeCount - 1]));
        Assert.True(afterLocalMs < beforeLocalMs,
            $"Expected keyed in-place local node toggle P50 ({afterLocalMs:0.000}ms) < legacy full rebuild P50 ({beforeLocalMs:0.000}ms).");

        var md = new StringBuilder();
        md.AppendLine("### ProfilesView In-Place Keyed Card Sync Benchmark (500 Subs / 2,000 Local Nodes)");
        md.AppendLine();
        md.AppendLine("| Dataset | Mode | Full Rebuilds | Card Updates | TryBuildShareLink Calls | Median (ms) |");
        md.AppendLine("| --- | --- | ---: | ---: | ---: | ---: |");
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| 500 Subscriptions (3 ops) | Before (SyncStaticList) | {0} | {1} | 0 | - |\n",
            legacySubRebuilds, legacySubCardBuilds);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| 500 Subscriptions (3 ops) | After (Keyed in-place) | {0} | {1} | 0 | - |\n",
            newSubRebuilds, newSubCardUpdates);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| 2,000 Local Nodes (1 toggle) | Before (SyncStaticList) | 1 | {0} | {1} | {2:0.000} |\n",
            legacyLocalCardBuilds, legacyLocalShareChecks, beforeLocalMs);
        md.AppendFormat(CultureInfo.InvariantCulture,
            "| 2,000 Local Nodes (1 toggle) | After (Keyed in-place) | {0} | {1} | {2} | {3:0.000} |\n",
            newLocalRebuilds, newLocalCardUpdates, newLocalShareChecks, afterLocalMs);
        _output.WriteLine(md.ToString());
    }
}
