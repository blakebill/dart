using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Services;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Xunit;

namespace Dart.Tests;

public sealed class UiLogicAndRegressionTests
{
    private static List<LogEntry> MakeLogs(long startSeq, int count)
    {
        var list = new List<LogEntry>(count);
        var baseTime = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < count; i++)
        {
            list.Add(new LogEntry
            {
                Sequence = startSeq + i,
                Timestamp = baseTime.AddSeconds(i),
                Level = (i % 4) switch { 0 => "info", 1 => "debug", 2 => "warning", _ => "error" },
                Line = $"[test] log entry #{startSeq + i}"
            });
        }
        return list;
    }

    [Fact]
    public void LogWindowPlanner_ComputeSlice_CapsVisibleWindowAndTracksHiddenCount()
    {
        Assert.Equal(new LogWindowSlice(0, 0, 0), LogWindowPlanner.ComputeSlice(0, 60));
        Assert.Equal(new LogWindowSlice(0, 25, 0), LogWindowPlanner.ComputeSlice(25, 60));
        Assert.Equal(new LogWindowSlice(0, 60, 0), LogWindowPlanner.ComputeSlice(60, 60));
        Assert.Equal(new LogWindowSlice(340, 60, 340), LogWindowPlanner.ComputeSlice(400, 60));
        Assert.Equal(new LogWindowSlice(260, 140, 260), LogWindowPlanner.ComputeSlice(400, 140));
        Assert.Equal(new LogWindowSlice(0, 400, 0), LogWindowPlanner.ComputeSlice(400, 400));
    }

    [Fact]
    public void LogWindowPlanner_PlanSync_UsesFastPathsForAppendPrependAndRingRotation()
    {
        // 1. Pure tail append: [1..60] -> [1..65]
        var cur = Enumerable.Range(1, 60).Select(i => (long)i).ToArray();
        var entries65 = MakeLogs(1, 65);
        var appendPlan = LogWindowPlanner.PlanSync(cur, entries65, windowStart: 0, visibleCount: 65, sameFilterAndStyle: true);
        Assert.Equal(LogWindowSyncKind.AppendTail, appendPlan.Kind);
        Assert.Equal(60, appendPlan.AppendFromOffset);

        // 2. Pure head prepend (ExpandEarlierLogs): [341..400] -> [261..400]
        var curTail = Enumerable.Range(341, 60).Select(i => (long)i).ToArray();
        var entries400 = MakeLogs(1, 400);
        var prependPlan = LogWindowPlanner.PlanSync(curTail, entries400, windowStart: 260, visibleCount: 140, sameFilterAndStyle: true);
        Assert.Equal(LogWindowSyncKind.PrependHead, prependPlan.Kind);
        Assert.Equal(80, prependPlan.PrependCount);

        // 3. Ring-buffer slide at 400 cap: [341..400] -> [344..403] (3 new logs shifted window by 3)
        var entriesShifted = MakeLogs(4, 400);
        var slidePlan = LogWindowPlanner.PlanSync(curTail, entriesShifted, windowStart: 340, visibleCount: 60, sameFilterAndStyle: true);
        Assert.Equal(LogWindowSyncKind.SlideRingBuffer, slidePlan.Kind);
        Assert.Equal(3, slidePlan.RemoveFromHeadCount);
        Assert.Equal(57, slidePlan.AppendFromOffset);

        // 4. Filter/theme/wrap change forces FullRebind
        var styleChangedPlan = LogWindowPlanner.PlanSync(curTail, entriesShifted, windowStart: 340, visibleCount: 60, sameFilterAndStyle: false);
        Assert.Equal(LogWindowSyncKind.FullRebind, styleChangedPlan.Kind);

        // 5. Completely disjoint burst (> window size) falls back cleanly to FullRebind
        var disjointEntries = MakeLogs(1000, 60);
        var disjointPlan = LogWindowPlanner.PlanSync(curTail, disjointEntries, windowStart: 0, visibleCount: 60, sameFilterAndStyle: true);
        Assert.Equal(LogWindowSyncKind.FullRebind, disjointPlan.Kind);

        // 6. Empty target returns Clear
        var clearPlan = LogWindowPlanner.PlanSync(curTail, [], windowStart: 0, visibleCount: 0, sameFilterAndStyle: true);
        Assert.Equal(LogWindowSyncKind.Clear, clearPlan.Kind);
    }

    [Fact]
    public void CoreManager_LogRingBuffer_EnforcesCapLineBoundsAndThroughput()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-log-perf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new AppStore(tempDir);
            using var core = new CoreManager(store, bundledBinDirectory: tempDir);

            var hugeLine = new string('x', 4096);
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < 2000; i++)
                core.AppendGuiLog(i == 1999 ? hugeLine : $"msg #{i} level=info");
            sw.Stop();

            var recent = core.GetRecentLogs();
            Assert.Equal(400, recent.Count);
            Assert.Equal(1601, recent[0].Sequence);
            Assert.Equal(2000, recent[^1].Sequence);
            Assert.True(recent[^1].Line.Length <= 2048, $"Expected line length <= 2048, got {recent[^1].Line.Length}");
            Assert.True(sw.ElapsedMilliseconds < 1500, $"2000 log appends took too long: {sw.ElapsedMilliseconds}ms");

            // Sequences strictly monotonic
            for (var i = 1; i < recent.Count; i++)
                Assert.True(recent[i].Sequence > recent[i - 1].Sequence);

            core.ClearLogs();
            Assert.Empty(core.GetRecentLogs());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void I18n_AllCatalogKeysHaveNonEmptyZhAndEnTranslations_AndFormattersWork()
    {
        Assert.NotEmpty(I18n.AllKeys);
        foreach (var key in I18n.AllKeys)
        {
            var zh = I18n.T(key, "zh");
            var en = I18n.T(key, "en");
            Assert.False(string.IsNullOrWhiteSpace(zh), $"Missing zh translation for '{key}'");
            Assert.False(string.IsNullOrWhiteSpace(en), $"Missing en translation for '{key}'");
            Assert.NotEqual(key, zh);
            Assert.NotEqual(key, en);
        }

        Assert.Equal("unknown.missing.key", I18n.T("unknown.missing.key", "en"));
        Assert.Equal("节点与策略", I18n.T("nav.nodes", "zh"));
        Assert.Equal("Nodes & Groups", I18n.T("nav.nodes", "en"));
        Assert.Equal("配置与订阅", I18n.T("nav.subs", "zh"));
        Assert.Equal("Profiles", I18n.T("nav.subs", "en"));
        Assert.Equal("当前配置", I18n.T("profile.active", "zh"));
        Assert.Equal("Active Profile", I18n.T("profile.active", "en"));
        Assert.Equal("切换当前配置", I18n.T("profile.switchActive", "zh"));
        Assert.Equal("Switch Active Profile", I18n.T("profile.switchActive", "en"));
        Assert.Equal("仅本地节点", I18n.T("profile.localOnly", "zh"));
        Assert.Equal("Local Nodes Only", I18n.T("profile.localOnly", "en"));
        Assert.Equal("未启用配置", I18n.T("profile.noneActive", "zh"));
        Assert.Equal("No Active Profile", I18n.T("profile.noneActive", "en"));
        Assert.Equal("暂无配置", I18n.T("profile.none", "zh"));
        Assert.Equal("No Profiles", I18n.T("profile.none", "en"));
        Assert.Equal("管理配置", I18n.T("profile.manage", "zh"));
        Assert.Equal("Manage Profiles", I18n.T("profile.manage", "en"));
        Assert.Equal("可用节点", I18n.T("dash.availableNodes", "zh"));
        Assert.Equal("Available Nodes", I18n.T("dash.availableNodes", "en"));
        Assert.Equal("路由与 DNS", I18n.T("settings.catRouting", "zh"));
        Assert.Equal("Routing & DNS", I18n.T("settings.catRouting", "en"));
        Assert.Equal("使用精简内置分流规则", I18n.T("settings.builtinRules", "zh"));
        Assert.Equal("Built-in Rules", I18n.T("settings.builtinRules", "en"));
        Assert.Equal("0 B", I18n.FormatBytes(0));
        Assert.Equal("1.50 KB", I18n.FormatBytes(1536));
        Assert.Equal("0 B/s", I18n.FormatRate(0));
        Assert.Equal("1.5 KB/s", I18n.FormatRate(1536));
        Assert.Equal(10 * 1024, I18n.ComputeNiceGraphCeiling(0));
        Assert.Equal(10 * 1024, I18n.ComputeNiceGraphCeiling(4096));
        Assert.Equal(5.0 * 1024 * 1024, I18n.ComputeNiceGraphCeiling(3.6 * 1024 * 1024));
        Assert.Equal(10.0 * 1024 * 1024, I18n.ComputeNiceGraphCeiling(5.1 * 1024 * 1024));
        Assert.Equal("0 B/s", I18n.FormatGraphScaleRate(0));
        Assert.Equal("10 KB/s", I18n.FormatGraphScaleRate(10 * 1024));
        Assert.Equal("5 MB/s", I18n.FormatGraphScaleRate(5 * 1024 * 1024));
        Assert.Equal("3.6 MB/s", I18n.FormatGraphScaleRate(3.6 * 1024 * 1024));
    }

    [Fact]
    public void UiSelfTestReport_RoundTripsThroughAotSourceGeneratedJsonContext()
    {
        var report = new UiSelfTestReport
        {
            Passed = true,
            AppVersion = AppConstants.AppVersion,
            IsNativeAot = false,
            RuntimeDescription = ".NET 10",
            TotalDurationMs = 420.5,
            UnhandledExceptionCount = 0,
            MetricsMs = new Dictionary<string, double> { ["logs.coldNavMs"] = 6.2 },
            Checks =
            [
                new UiSelfTestCheckResult { Name = "lifecycle.all_pages", Passed = true, DurationMs = 110.2, Detail = "8/8 OK" }
            ]
        };

        var json = JsonSerializer.Serialize(report, DartJsonContext.Default.UiSelfTestReport);
        var roundTrip = JsonSerializer.Deserialize(json, DartJsonContext.Default.UiSelfTestReport);
        Assert.NotNull(roundTrip);
        Assert.True(roundTrip!.Passed);
        Assert.Equal(report.AppVersion, roundTrip.AppVersion);
        Assert.Single(roundTrip.Checks);
        Assert.Equal(6.2, roundTrip.MetricsMs["logs.coldNavMs"]);
    }

    [Fact]
    public void AutoNodeSelector_IncludesCurrentNodeRemembersAcrossBatchesAndAppliesHysteresis()
    {
        var selector = new AutoNodeSelector();
        var nodes = Enumerable.Range(1, 30).Select(i => $"Node-{i:00}").ToList();

        // Batch 1: current node is Node-25 (outside first 16) -> must still be included in probe batch
        var batch1 = selector.BuildProbeBatch(nodes, currentNode: "Node-25", pinnedNode: null, forceAll: false);
        Assert.Contains("Node-25", batch1);
        Assert.Equal(16, batch1.Count);

        // Record batch 1: Node-25 is 80ms, Node-01 is 65ms (only 15ms faster < 30ms tolerance -> stay on Node-25)
        selector.RecordSamples([("Node-25", 80), ("Node-01", 65), ("Node-02", 140)], nowMs: 1000);
        Assert.Equal("Node-25", selector.ChooseTargetNode(nodes, "Node-25", nowMs: 1000));

        // Batch 2 rotates to later nodes where all are slower (250ms), while Node-25 stays healthy (82ms)
        // Must NOT flap onto a 250ms node just because the rotated batch only saw slow nodes
        var batch2 = selector.BuildProbeBatch(nodes, currentNode: "Node-25", pinnedNode: null, forceAll: false);
        Assert.Contains("Node-25", batch2);
        selector.RecordSamples([("Node-25", 82), ("Node-17", 250), ("Node-18", 260)], nowMs: 61_000);
        Assert.Equal("Node-25", selector.ChooseTargetNode(nodes, "Node-25", nowMs: 61_000));

        // Challenger Node-19 is 40ms (>= 30ms AND >= 15% faster than 82ms) -> switches cleanly
        selector.RecordSamples([("Node-19", 40)], nowMs: 62_000);
        Assert.Equal("Node-19", selector.ChooseTargetNode(nodes, "Node-25", nowMs: 62_000));

        // If current node fails (null delay), immediately fails over to best cached healthy node (Node-01 = 65ms)
        selector.RecordSamples([("Node-19", null)], nowMs: 122_000);
        Assert.Equal("Node-01", selector.ChooseTargetNode(nodes, "Node-19", nowMs: 122_000));
    }

    [Fact]
    public void CoreConfigBuilder_NetworkChainHardening_PreservesPrivateDnsAndAlignsIpv6QuicAndKeepAlive()
    {
        var baseProfile = new HydratedSubscription
        {
            Id = "chain-test",
            Name = "Chain Test",
            Format = "clash",
            Nodes =
            [
                new ProxyNode { Name = "HK-01", Type = "ss", Server = "hk.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "secret" },
                new ProxyNode { Name = "JP-TLS", Type = "trojan", Server = "jp.example.com", Port = 443, Password = "secret" }
            ],
            ClashRules = ["MATCH,🚀 Proxy"]
        };

        // 1. New defaults: EnableIpv6=false, BlockQuic=true, IP-literal 8.8.8.8 DoH (no dns.google), keep-alive, TUN mtu=1500 preserved,
        //    and ordinary TLS nodes do NOT get client-fingerprint forcefully injected.
        var defaultSettings = new AppSettings { EnableTun = true };
        Assert.False(defaultSettings.EnableIpv6);
        Assert.True(defaultSettings.BlockQuic);

        var builtDefault = CoreConfigBuilder.Build(baseProfile, new CoreConfigBuildOptions
        {
            Settings = defaultSettings,
            HasGeoData = true
        });
        Assert.Contains("ipv6: false", builtDefault.Yaml);
        Assert.Contains("keep-alive-idle: 15", builtDefault.Yaml);
        Assert.Contains("keep-alive-interval: 15", builtDefault.Yaml);
        Assert.DoesNotContain("client-fingerprint:", builtDefault.Yaml);
        Assert.DoesNotContain("global-client-fingerprint:", builtDefault.Yaml);
        Assert.Contains("https://8.8.8.8/dns-query", builtDefault.Yaml);
        Assert.DoesNotContain("https://dns.google/dns-query", builtDefault.Yaml);
        Assert.Contains("mtu: 1500", builtDefault.Yaml);
        Assert.DoesNotContain("inet6-address:", builtDefault.Yaml);
        Assert.DoesNotContain("fake-ip-range6:", builtDefault.Yaml);
        Assert.Contains("AND,((NETWORK,UDP),(DST-PORT,443),(NOT,((GEOSITE,cn)))),REJECT", builtDefault.Yaml);

        // 2. TUN + EnableIpv6=true adds both inet6-address and fake-ip-range6 so AAAA does not bypass TUN
        var builtDualStack = CoreConfigBuilder.Build(baseProfile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { EnableTun = true, EnableIpv6 = true, DnsStrategy = "prefer_ipv4", BlockQuic = false },
            HasGeoData = true
        });
        Assert.Contains("ipv6: true", builtDualStack.Yaml);
        Assert.Contains("inet6-address:", builtDualStack.Yaml);
        Assert.Contains("fake-ip-range6:", builtDualStack.Yaml);
        Assert.DoesNotContain("AND,((NETWORK,UDP),(DST-PORT,443)", builtDualStack.Yaml);

        // 3. DnsStrategy=ipv4_only forces IPv6 off even when EnableDnsOverride=false
        var builtIpv4Only = CoreConfigBuilder.Build(baseProfile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { EnableTun = true, EnableIpv6 = true, EnableDnsOverride = false, DnsStrategy = "ipv4_only" },
            HasGeoData = true
        });
        Assert.Contains("ipv6: false", builtIpv4Only.Yaml);
        Assert.DoesNotContain("inet6-address:", builtIpv4Only.Yaml);
        Assert.DoesNotContain("fake-ip-range6:", builtIpv4Only.Yaml);

        // 4. Profile with private DoH scopes it strictly to node domains (#DIRECT) while keeping global split DNS & respect-rules: true
        const string privateDnsYaml = """
            dns:
              enable: true
              default-nameserver: [223.5.5.5]
              nameserver:
                - https://private-doh.vendor.example:44443/dns-query/uuid-abc
              nameserver-policy:
                '+.corp.internal': 10.0.0.53
            proxies:
              - name: HK-01
                type: ss
                server: hk.example.com
                port: 8388
                cipher: aes-256-gcm
                password: secret
            rules:
              - GEOIP,CN,DIRECT
              - MATCH,🚀 Proxy
            """;
        var parsedPrivate = SubscriptionService.ParseContent(privateDnsYaml);
        var builtPrivate = CoreConfigBuilder.Build(new HydratedSubscription
        {
            Id = "priv-dns",
            Name = "Priv",
            Format = "clash",
            Nodes = parsedPrivate.Nodes,
            ClashRules = parsedPrivate.ClashRules,
            ClashDns = parsedPrivate.ClashDns
        }, new CoreConfigBuildOptions { Settings = new AppSettings { UseProfileDns = true, EnableTun = true }, HasGeoData = true });
        Assert.Contains("proxy-server-nameserver-policy:", builtPrivate.Yaml);
        Assert.Contains("hk.example.com:", builtPrivate.Yaml);
        Assert.Contains("https://private-doh.vendor.example:44443/dns-query/uuid-abc#DIRECT", builtPrivate.Yaml);
        Assert.Contains("respect-rules: true", builtPrivate.Yaml);
        Assert.Contains("'geosite:gfw,geolocation-!cn':", builtPrivate.Yaml);

        // 5. Profile with explicit #Proxy detour on fallback DoH enables respect-rules: true so DoH stays proxied
        const string proxyDetourDnsYaml = """
            dns:
              enable: true
              default-nameserver: [223.5.5.5]
              nameserver:
                - https://doh.pub/dns-query
              fallback:
                - https://1.1.1.1/dns-query#Proxy
            proxies:
              - name: HK-01
                type: ss
                server: hk.example.com
                port: 8388
                cipher: aes-256-gcm
                password: secret
            rules:
              - GEOIP,CN,DIRECT
              - MATCH,🚀 Proxy
            """;
        var parsedDetour = SubscriptionService.ParseContent(proxyDetourDnsYaml);
        var builtDetour = CoreConfigBuilder.Build(new HydratedSubscription
        {
            Id = "detour-dns",
            Name = "Detour",
            Format = "clash",
            Nodes = parsedDetour.Nodes,
            ClashRules = parsedDetour.ClashRules,
            ClashDns = parsedDetour.ClashDns
        }, new CoreConfigBuildOptions { Settings = new AppSettings { UseProfileDns = true, EnableTun = true }, HasGeoData = true });
        Assert.Contains("respect-rules: true", builtDetour.Yaml);

        // 6. REALITY node without client-fingerprint receives chrome fallback; legacy top-level global-client-fingerprint migrates per-node without altering explicit overrides or SS
        const string legacyFpYaml = """
            global-client-fingerprint: firefox
            proxies:
              - name: SS-01
                type: ss
                server: ss.example.com
                port: 8388
                cipher: aes-256-gcm
                password: secret
              - name: Trojan-Inherit
                type: trojan
                server: tr.example.com
                port: 443
                password: secret
              - name: Vless-Explicit
                type: vless
                server: vl.example.com
                port: 443
                uuid: 11111111-1111-1111-1111-111111111111
                tls: true
                client-fingerprint: safari
            rules:
              - MATCH,🚀 Proxy
            """;
        var parsedLegacyFp = SubscriptionService.ParseContent(legacyFpYaml);
        var ssNode = Assert.Single(parsedLegacyFp.Nodes, n => n.Name == "SS-01");
        var trojanNode = Assert.Single(parsedLegacyFp.Nodes, n => n.Name == "Trojan-Inherit");
        var vlessNode = Assert.Single(parsedLegacyFp.Nodes, n => n.Name == "Vless-Explicit");
        Assert.Null(ssNode.ClientFingerprint);
        Assert.Equal("firefox", trojanNode.ClientFingerprint);
        Assert.Equal("safari", vlessNode.ClientFingerprint);

        var builtLegacyFp = CoreConfigBuilder.Build(new HydratedSubscription
        {
            Id = "legacy-fp",
            Name = "LegacyFP",
            Format = "clash",
            Nodes =
            [
                .. parsedLegacyFp.Nodes,
                new ProxyNode
                {
                    Name = "Reality-NoFp",
                    Type = "vless",
                    Server = "re.example.com",
                    Port = 443,
                    Uuid = "22222222-2222-2222-2222-222222222222",
                    Tls = true,
                    Servername = "www.microsoft.com",
                    Reality = new RealityOptions { PublicKey = "cHVibGlja2V5MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM", ShortId = "01ab" }
                }
            ],
            ClashRules = parsedLegacyFp.ClashRules
        }, new CoreConfigBuildOptions { Settings = new AppSettings(), HasGeoData = true });
        Assert.DoesNotContain("global-client-fingerprint:", builtLegacyFp.Yaml);
        Assert.Contains("client-fingerprint: firefox", builtLegacyFp.Yaml);
        Assert.Contains("client-fingerprint: safari", builtLegacyFp.Yaml);
        Assert.Contains("client-fingerprint: chrome", builtLegacyFp.Yaml);

        // 7. Profile with overseas public fallback WITHOUT #Proxy detour does NOT get heuristic respect-rules: true,
        //    and profile with RULE-SET rules does NOT get GEOIP,CN,DIRECT forcefully injected before MATCH.
        const string ruleSetAndPlainFallbackYaml = """
            dns:
              enable: true
              default-nameserver: [223.5.5.5]
              nameserver:
                - https://doh.pub/dns-query
              fallback:
                - https://1.1.1.1/dns-query
            proxies:
              - name: HK-01
                type: ss
                server: hk.example.com
                port: 8388
                cipher: aes-256-gcm
                password: secret
            rule-providers:
              cncidr:
                type: http
                behavior: ipcidr
                url: https://example.com/cncidr.yaml
                format: yaml
            rules:
              - RULE-SET,cncidr,DIRECT
              - MATCH,🚀 Proxy
            """;
        var parsedRuleSet = SubscriptionService.ParseContent(ruleSetAndPlainFallbackYaml);
        var builtRuleSet = CoreConfigBuilder.Build(new HydratedSubscription
        {
            Id = "ruleset-no-geoip",
            Name = "RuleSet",
            Format = "clash",
            Nodes = parsedRuleSet.Nodes,
            ClashRules = parsedRuleSet.ClashRules,
            ClashRuleProviders = parsedRuleSet.ClashRuleProviders,
            ClashDns = parsedRuleSet.ClashDns
        }, new CoreConfigBuildOptions { Settings = new AppSettings { UseProfileDns = true, EnableTun = true }, HasGeoData = true });
        Assert.Contains("respect-rules: true", builtRuleSet.Yaml);
        Assert.Contains("RULE-SET,cncidr,DIRECT", builtRuleSet.Yaml);
        Assert.DoesNotContain("GEOIP,CN,DIRECT", builtRuleSet.Yaml);

        // 8. TunStrictRoute defaults to true and respects false; TUN stack defaults to userspace smoltcp on Fletch
        // to avoid Windows 11 24H2 kernel TCP/WFP 0x133 BSODs, while supporting explicit opt-in system stack & 9000 jumbo MTU
        var defOpts = new AppSettings();
        Assert.True(defOpts.TunStrictRoute);
        Assert.Equal("smoltcp", defOpts.TunStack);
        Assert.Equal(1500, defOpts.TunMtu);
        Assert.Contains("strict-route: true", builtDefault.Yaml);
        Assert.Contains("stack: smoltcp", builtDefault.Yaml);
        Assert.DoesNotContain("stack: mixed", builtDefault.Yaml);

        var repaired = new AppSettings { TunStack = "mixed", TunMtu = 0 };
        Assert.True(AppStore.RepairSettings(repaired));
        Assert.Equal("smoltcp", repaired.TunStack);
        Assert.Equal(1500, repaired.TunMtu);

        var repairedGvisor = new AppSettings { TunStack = "gvisor" };
        Assert.True(AppStore.RepairSettings(repairedGvisor));
        Assert.Equal("smoltcp", repairedGvisor.TunStack);

        var builtJumboSystem = CoreConfigBuilder.Build(baseProfile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { EnableTun = true, TunStack = "system", TunMtu = 9000 },
            HasGeoData = true
        });
        Assert.Contains("stack: system", builtJumboSystem.Yaml);
        Assert.Contains("mtu: 9000", builtJumboSystem.Yaml);
        var builtNonStrictNoGeo = CoreConfigBuilder.Build(baseProfile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { EnableTun = true, TunStrictRoute = false, BlockQuic = true },
            HasGeoData = false
        });
        Assert.Contains("strict-route: false", builtNonStrictNoGeo.Yaml);
        Assert.DoesNotContain("DST-PORT,443", builtNonStrictNoGeo.Yaml);
    }

    [Fact]
    public void NetworkRecoveryDecision_HandlesResumeGracePeriodAndPhysicalChanges()
    {
        // Network-change ignored during initial 5s TUN startup grace window
        Assert.False(DartController.ShouldExecuteNetworkRecovery(
            isPowerResume: false,
            previousPhysicalKey: "eth0|AA|ipv4|192.168.1.10",
            currentPhysicalKey: "eth0|AA|ipv4|192.168.1.20",
            nowMs: 13_000,
            coreStartedAtMs: 10_000,
            lastRecoveryCompletedAtMs: 0));

        // Network-change ignored when physical fingerprint did not change (e.g. TUN/virtual churn)
        Assert.False(DartController.ShouldExecuteNetworkRecovery(
            isPowerResume: false,
            previousPhysicalKey: "eth0|AA|ipv4|192.168.1.10",
            currentPhysicalKey: "eth0|AA|ipv4|192.168.1.10",
            nowMs: 20_000,
            coreStartedAtMs: 10_000,
            lastRecoveryCompletedAtMs: 0));

        // Network-change ignored when physical NIC is transiently offline (empty fingerprint)
        Assert.False(DartController.ShouldExecuteNetworkRecovery(
            isPowerResume: false,
            previousPhysicalKey: "eth0|AA|ipv4|192.168.1.10",
            currentPhysicalKey: "",
            nowMs: 20_000,
            coreStartedAtMs: 10_000,
            lastRecoveryCompletedAtMs: 0));

        // Network-change triggers once physical interface/IP genuinely changes after grace window
        Assert.True(DartController.ShouldExecuteNetworkRecovery(
            isPowerResume: false,
            previousPhysicalKey: "eth0|AA|ipv4|192.168.1.10",
            currentPhysicalKey: "wifi|BB|ipv4|10.0.0.5",
            nowMs: 20_000,
            coreStartedAtMs: 10_000,
            lastRecoveryCompletedAtMs: 0));

        // Power resume triggers even when the same home Wi-Fi IP returns after sleep
        Assert.True(DartController.ShouldExecuteNetworkRecovery(
            isPowerResume: true,
            previousPhysicalKey: "wifi|BB|ipv4|10.0.0.5",
            currentPhysicalKey: "wifi|BB|ipv4|10.0.0.5",
            nowMs: 25_000,
            coreStartedAtMs: 10_000,
            lastRecoveryCompletedAtMs: 20_000));

        // Duplicate resume event within 4s cooldown is deduplicated (PBT_APMRESUMEAUTOMATIC + PBT_APMRESUMESUSPEND)
        Assert.False(DartController.ShouldExecuteNetworkRecovery(
            isPowerResume: true,
            previousPhysicalKey: "wifi|BB|ipv4|10.0.0.5",
            currentPhysicalKey: "wifi|BB|ipv4|10.0.0.5",
            nowMs: 27_000,
            coreStartedAtMs: 10_000,
            lastRecoveryCompletedAtMs: 25_000));
    }

    [Fact]
    public void ReleaseNotesCatalog_BilingualWhatsNewAndFirstLaunchAfterUpdate()
    {
        // 1. Current app version is 3.5.0; verify effective catalog resolution & bilingual zh/en content
        var curVer = AppConstants.AppVersion;
        Assert.Equal("3.5.0", curVer);
        Assert.True(ReleaseNotesCatalog.TryGetForVersion(curVer, out var entry));
        Assert.NotNull(entry);
        Assert.True(ReleaseNotesCatalog.TryGetEffectiveForVersion(curVer, out var effectiveEntry));
        Assert.Equal(curVer, effectiveEntry!.Version);
        Assert.True(ReleaseNotesCatalog.TryGetEffectiveForVersion("3.5.9", out var minor35Fallback));
        Assert.Equal("3.5.0", minor35Fallback!.Version);
        Assert.True(ReleaseNotesCatalog.TryGetEffectiveForVersion("3.4.9", out var minor34Fallback));
        Assert.Equal("3.4.0", minor34Fallback!.Version);
        Assert.True(ReleaseNotesCatalog.TryGetEffectiveForVersion("3.3.9", out var minor33Fallback));
        Assert.Equal("3.3.0", minor33Fallback!.Version);
        Assert.True(ReleaseNotesCatalog.TryGetEffectiveForVersion("3.2.9", out var minor32Fallback));
        Assert.Equal("3.2.3", minor32Fallback!.Version);
        Assert.True(ReleaseNotesCatalog.TryGetEffectiveForVersion("3.1.9", out var minorPatchFallback));
        Assert.Equal("3.1.1", minorPatchFallback!.Version);
        Assert.True(ReleaseNotesCatalog.TryGetEffectiveForVersion("3.0.9", out var patchFallbackEntry));
        Assert.Equal("3.0.0", patchFallbackEntry!.Version);
        Assert.True(ReleaseNotesCatalog.TryGetEffectiveForVersion("2.3.4", out var legacyPatchFallback));
        Assert.Equal("2.3.3", legacyPatchFallback!.Version);
        Assert.False(ReleaseNotesCatalog.TryGetEffectiveForVersion("4.0.0", out _));
        Assert.False(string.IsNullOrWhiteSpace(entry!.TitleZh));
        Assert.False(string.IsNullOrWhiteSpace(entry.TitleEn));
        Assert.False(string.IsNullOrWhiteSpace(entry.SubtitleZh));
        Assert.False(string.IsNullOrWhiteSpace(entry.SubtitleEn));
        Assert.NotEmpty(entry.Sections);
        foreach (var sec in entry.Sections)
        {
            Assert.False(string.IsNullOrWhiteSpace(sec.HeadingZh));
            Assert.False(string.IsNullOrWhiteSpace(sec.HeadingEn));
            Assert.NotEmpty(sec.ItemsZh);
            Assert.Equal(sec.ItemsZh.Count, sec.ItemsEn.Count);
        }

        // 1b. Recent releases list exposes the latest 5 prior 3.x entries without legacy 1.x entries
        var recent = ReleaseNotesCatalog.GetRecentEntries(curVer);
        Assert.Equal(["3.4.0", "3.3.0", "3.2.3", "3.2.2", "3.2.1"], recent.Select(r => r.Version).ToList());
        foreach (var recentEntry in recent)
        {
            Assert.False(string.IsNullOrWhiteSpace(recentEntry.TitleZh));
            Assert.False(string.IsNullOrWhiteSpace(recentEntry.TitleEn));
            Assert.False(string.IsNullOrWhiteSpace(recentEntry.SubtitleZh));
            Assert.False(string.IsNullOrWhiteSpace(recentEntry.SubtitleEn));
            Assert.NotEmpty(recentEntry.Sections);
            foreach (var sec in recentEntry.Sections)
            {
                Assert.False(string.IsNullOrWhiteSpace(sec.HeadingZh));
                Assert.False(string.IsNullOrWhiteSpace(sec.HeadingEn));
                Assert.NotEmpty(sec.ItemsZh);
                Assert.Equal(sec.ItemsZh.Count, sec.ItemsEn.Count);
            }
        }
        Assert.Empty(ReleaseNotesCatalog.GetRecentEntries("1.1.0"));

        // 2. Pure decision matrix (including future patch fallback 3.2.9 -> 3.2.3, 3.1.9 -> 3.1.1 & 3.0.9 -> 3.0.0 vs cross-major 2.3.4 -> 3.0.9)
        Assert.False(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, null, hadExistingConfig: false, hasPendingUpdateMarker: false));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, null, hadExistingConfig: true, hasPendingUpdateMarker: false));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, "1.1.0", hadExistingConfig: true, hasPendingUpdateMarker: false));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, "2.3.0", hadExistingConfig: true, hasPendingUpdateMarker: false));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, "2.3.4", hadExistingConfig: true, hasPendingUpdateMarker: false));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, "3.0.0", hadExistingConfig: true, hasPendingUpdateMarker: false));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, "3.1.0", hadExistingConfig: true, hasPendingUpdateMarker: false));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, "3.1.1", hadExistingConfig: true, hasPendingUpdateMarker: false));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, "3.2.0", hadExistingConfig: true, hasPendingUpdateMarker: false));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, "3.2.1", hadExistingConfig: true, hasPendingUpdateMarker: false));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, "3.2.2", hadExistingConfig: true, hasPendingUpdateMarker: false));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, "3.2.3", hadExistingConfig: true, hasPendingUpdateMarker: false));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, "3.3.0", hadExistingConfig: true, hasPendingUpdateMarker: false));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, "3.4.0", hadExistingConfig: true, hasPendingUpdateMarker: false));
        Assert.False(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, curVer, hadExistingConfig: true, hasPendingUpdateMarker: false));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, null, hadExistingConfig: false, hasPendingUpdateMarker: true));
        Assert.False(ReleaseNotesCatalog.ShouldShowWhatsNew(curVer, curVer, hadExistingConfig: true, hasPendingUpdateMarker: true));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew("3.5.9", "3.4.0", hadExistingConfig: true, hasPendingUpdateMarker: true));
        Assert.False(ReleaseNotesCatalog.ShouldShowWhatsNew("3.5.9", "3.5.0", hadExistingConfig: true, hasPendingUpdateMarker: true));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew("3.4.9", "3.3.0", hadExistingConfig: true, hasPendingUpdateMarker: true));
        Assert.False(ReleaseNotesCatalog.ShouldShowWhatsNew("3.4.9", "3.4.0", hadExistingConfig: true, hasPendingUpdateMarker: true));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew("3.3.9", "3.2.3", hadExistingConfig: true, hasPendingUpdateMarker: true));
        Assert.False(ReleaseNotesCatalog.ShouldShowWhatsNew("3.3.9", "3.3.0", hadExistingConfig: true, hasPendingUpdateMarker: true));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew("3.2.9", "3.2.2", hadExistingConfig: true, hasPendingUpdateMarker: true));
        Assert.False(ReleaseNotesCatalog.ShouldShowWhatsNew("3.2.9", "3.2.3", hadExistingConfig: true, hasPendingUpdateMarker: true));
        Assert.False(ReleaseNotesCatalog.ShouldShowWhatsNew("3.1.9", "3.1.1", hadExistingConfig: true, hasPendingUpdateMarker: true));
        Assert.False(ReleaseNotesCatalog.ShouldShowWhatsNew("3.0.9", "3.0.0", hadExistingConfig: true, hasPendingUpdateMarker: true));
        Assert.True(ReleaseNotesCatalog.ShouldShowWhatsNew("3.0.9", "2.3.4", hadExistingConfig: true, hasPendingUpdateMarker: false));

        // 3. End-to-end AppStore + DartController lifecycle (fresh install vs upgrade from older version vs acknowledged repeat)
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-whatsnew-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var freshDir = Path.Combine(tempRoot, "fresh");
            using (var freshCtrl = new DartController(freshDir))
            {
                Assert.False(freshCtrl.Store.HadExistingConfigOnLoad);
                Assert.Null(freshCtrl.PeekPendingWhatsNew());
                Assert.Equal(curVer, freshCtrl.Store.GetLastSeenAppVersion());
            }

            var upgradeDir = Path.Combine(tempRoot, "upgrade-from-100");
            Directory.CreateDirectory(upgradeDir);
            File.WriteAllText(Path.Combine(upgradeDir, "config.json"), """{"schemaVersion":4,"settings":{"language":"en"}}""");
            using (var upgCtrl = new DartController(upgradeDir))
            {
                Assert.True(upgCtrl.Store.HadExistingConfigOnLoad);
                var pending = upgCtrl.PeekPendingWhatsNew();
                Assert.NotNull(pending);
                Assert.Equal(curVer, pending!.Version);

                upgCtrl.AcknowledgeWhatsNew(pending.Version);
                Assert.Null(upgCtrl.PeekPendingWhatsNew());
                Assert.Equal(curVer, upgCtrl.Store.GetLastSeenAppVersion());
            }

            using (var secondLaunch = new DartController(upgradeDir))
            {
                Assert.Null(secondLaunch.PeekPendingWhatsNew());
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task RandomProfileName_PrivacyDefault_And_DnsRecordsSnapshotJsonContract()
    {
        // 1. Random profile name generator: 4 uppercase ASCII letters, avoids collisions case-insensitively
        var generated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 40; i++)
        {
            var name = DartController.GenerateRandomProfileName(generated);
            Assert.Matches("^[A-Z]{4}$", name);
            Assert.True(generated.Add(name), $"Expected unique random name, got duplicate '{name}'");
        }

        // 2. AddSubscriptionAsync assigns random uppercase letters when customName is blank (both YAML paste & HTTP URL)
        const string sampleYaml = """
            proxies:
              - name: Test-Socks
                type: socks5
                server: 127.0.0.1
                port: 1080
            """;

        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-randname-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var ctrl = new DartController(tempRoot);
            var pastedSub = await ctrl.AddSubscriptionAsync("", sampleYaml);
            Assert.Matches("^[A-Z]{4}$", pastedSub.Name);
            Assert.NotEqual("Local Profile", pastedSub.Name);

            var explicitSub = await ctrl.AddSubscriptionAsync("  MyWork  ", sampleYaml);
            Assert.Equal("MyWork", explicitSub.Name);

            // Serve subscription over local HTTP so we verify URL hostname ("127.0.0.1") is NOT leaked into Name
            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var bodyBytes = System.Text.Encoding.UTF8.GetBytes(sampleYaml);
            var serverTask = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                var reqBuf = new byte[4096];
                var totalRead = 0;
                while (totalRead < reqBuf.Length)
                {
                    var n = await stream.ReadAsync(reqBuf.AsMemory(totalRead));
                    if (n <= 0) break;
                    totalRead += n;
                    if (System.Text.Encoding.ASCII.GetString(reqBuf, 0, totalRead).Contains("\r\n\r\n", StringComparison.Ordinal))
                        break;
                }
                var header = $"HTTP/1.1 200 OK\r\nContent-Type: text/yaml; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(header));
                await stream.WriteAsync(bodyBytes);
                await stream.FlushAsync();
                try { client.Client.Shutdown(System.Net.Sockets.SocketShutdown.Send); } catch { }
                try { while (await stream.ReadAsync(reqBuf) > 0) { } } catch { }
            });

            var httpSub = await ctrl.AddSubscriptionAsync("   ", $"http://127.0.0.1:{port}/secret-sub-token");
            await serverTask;
            Assert.Matches("^[A-Z]{4}$", httpSub.Name);
            Assert.DoesNotContain("127.0.0.1", httpSub.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret", httpSub.Name, StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(pastedSub.Name, httpSub.Name);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        // 3. NativeAOT JSON source-gen contract for DnsRecordsSnapshot matches Fletch /fletch/dns/records schema
        const string sampleJson = """
            {
              "fakeIpEnabled": true,
              "cacheCount": 8,
              "fakeIpCount": 3,
              "totalQueries": 12,
              "cacheHits": 5,
              "fakeIpHits": 4,
              "errorCount": 1,
              "records": [
                {
                  "id": 42,
                  "time": "2026-11-30T16:00:00.000Z",
                  "domain": "api.github.com",
                  "qtype": "A",
                  "source": "fakeip",
                  "answers": ["198.18.0.7"],
                  "upstream": "fake-ip",
                  "latencyMs": 0,
                  "cached": false
                }
              ]
            }
            """;
        var parsed = JsonSerializer.Deserialize(sampleJson, DartJsonContext.Default.DnsRecordsSnapshot);
        Assert.NotNull(parsed);
        Assert.True(parsed!.Supported);
        Assert.True(parsed.FakeIpEnabled);
        Assert.Equal(12, parsed.TotalQueries);
        Assert.Equal(5, parsed.CacheHits);
        Assert.Equal(4, parsed.FakeIpHits);
        Assert.Equal(1, parsed.ErrorCount);
        Assert.Equal(8, parsed.CacheCount);
        Assert.Equal(3, parsed.FakeIpCount);
        Assert.Single(parsed.Records);
        Assert.Equal(42, parsed.Records[0].Id);
        Assert.Equal("api.github.com", parsed.Records[0].Domain);
        Assert.Equal("A", parsed.Records[0].Qtype);
        Assert.Equal("fakeip", parsed.Records[0].Source);
        Assert.Equal("fake-ip", parsed.Records[0].Upstream);
        Assert.Equal("198.18.0.7", Assert.Single(parsed.Records[0].Answers));
    }

    [Fact]
    public void ZashboardRemoved_ConfigBuilderOmitsExternalUiAndLegacyDirIsCleaned()
    {
        var profile = new HydratedSubscription
        {
            Id = "no-zash",
            Name = "NoZash",
            Nodes = [new ProxyNode { Name = "HK-01", Type = "ss", Server = "1.1.1.1", Port = 443, Cipher = "aes-128-gcm", Password = "p" }]
        };
        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { MixedPort = 27896, ClashApiPort = 29096 },
            Selected = "HK-01",
            ClashApiSecret = "sec-123",
            HasGeoData = false
        });

        Assert.DoesNotContain("external-ui", built.Yaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("zashboard", built.Yaml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("external-controller", built.Yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ConnectionSnapshotService_ComputesLiveRates_ArchivesClosedHistory_AndEnforcesRingCap()
    {
        using var api = new ClashApiClient();
        var svc = new ConnectionSnapshotService(api);

        var t0 = 1_700_000_000_000L;
        var snap1 = svc.ProcessRawResponse(new ConnectionsResponse
        {
            DownloadTotal = 10_000,
            UploadTotal = 2_000,
            Connections =
            [
                new ConnectionItem
                {
                    Id = "c1",
                    Start = "2026-12-01T10:00:00Z",
                    Download = 1_000,
                    Upload = 500,
                    Rule = "GEOSITE",
                    RulePayload = "youtube",
                    Chains = ["HK-01", AppConstants.AutoGroup],
                    Metadata = new ConnectionMetadata { Host = "www.youtube.com", DestinationIp = "142.250.1.1", DestinationPort = "443", SourceIp = "127.0.0.1", SourcePort = "55000", Type = "HTTPS", Network = "tcp", Process = "chrome.exe" }
                },
                new ConnectionItem
                {
                    Id = "c2",
                    Start = "2026-12-01T10:00:01Z",
                    Download = 4_000,
                    Upload = 1_000,
                    Rule = "DIRECT",
                    Chains = ["DIRECT"],
                    Metadata = new ConnectionMetadata { Host = "cn.bing.com", DestinationIp = "202.89.233.100", DestinationPort = "443", Network = "tcp", Process = "msedge.exe" }
                }
            ]
        }, t0);

        Assert.Equal(2, snap1.TotalConnections);
        Assert.Empty(snap1.ClosedRows);
        Assert.Equal(0, snap1.TotalDownRate);

        // Second sample 1000ms later: c1 grew by 2000B down / 1000B up; c2 closed
        var snap2 = svc.ProcessRawResponse(new ConnectionsResponse
        {
            DownloadTotal = 12_000,
            UploadTotal = 3_000,
            Connections =
            [
                new ConnectionItem
                {
                    Id = "c1",
                    Start = "2026-12-01T10:00:00Z",
                    Download = 3_000,
                    Upload = 1_500,
                    Rule = "GEOSITE",
                    RulePayload = "youtube",
                    Chains = ["HK-01", AppConstants.AutoGroup],
                    Metadata = new ConnectionMetadata { Host = "www.youtube.com", DestinationIp = "142.250.1.1", DestinationPort = "443", SourceIp = "127.0.0.1", SourcePort = "55000", Type = "HTTPS", Network = "tcp", Process = "chrome.exe" }
                }
            ]
        }, t0 + 1000);

        var c1 = Assert.Single(snap2.Rows);
        Assert.Equal(2_000, c1.DownloadRate);
        Assert.Equal(1_000, c1.UploadRate);
        Assert.Equal(2_000, snap2.TotalDownRate);
        Assert.Equal(1_000, snap2.TotalUpRate);
        Assert.Equal("127.0.0.1", c1.Metadata.SourceIp);
        Assert.Equal("HTTPS", c1.Metadata.Type);

        var closed = Assert.Single(snap2.ClosedRows);
        Assert.Equal("c2", closed.Id);
        Assert.Equal(t0 + 1000, closed.ClosedAtUnixMs);
        Assert.Equal(0, closed.DownloadRate);

        // Rapid poll within 50ms preserves previous rate (no flicker to 0)
        var snap3 = svc.ProcessRawResponse(new ConnectionsResponse
        {
            DownloadTotal = 12_000,
            UploadTotal = 3_000,
            Connections =
            [
                new ConnectionItem
                {
                    Id = "c1",
                    Start = "2026-12-01T10:00:00Z",
                    Download = 3_000,
                    Upload = 1_500,
                    Rule = "GEOSITE",
                    RulePayload = "youtube",
                    Chains = ["HK-01", AppConstants.AutoGroup],
                    Metadata = new ConnectionMetadata { Host = "www.youtube.com", DestinationIp = "142.250.1.1", DestinationPort = "443", Network = "tcp" }
                }
            ]
        }, t0 + 1050);
        Assert.Equal(2_000, snap3.Rows[0].DownloadRate);

        // Verify MaxUiConnections overflow does NOT falsely archive open connections > 500
        var manyOpen = Enumerable.Range(1, 550).Select(i => new ConnectionItem
        {
            Id = $"open-{i}",
            Start = "2026-12-01T10:00:05Z",
            Download = i * 10,
            Metadata = new ConnectionMetadata { Host = $"h{i}.example", Network = "tcp" }
        }).ToList();
        var snapMany = svc.ProcessRawResponse(new ConnectionsResponse { Connections = manyOpen }, t0 + 2000);
        Assert.Equal(550, snapMany.TotalConnections);
        Assert.Equal(ConnectionSnapshotService.MaxUiConnections, snapMany.Rows.Count);
        // Only c1 & c2 should be in ClosedRows (NOT any open-501..open-550)
        Assert.Equal(2, snapMany.ClosedRows.Count);

        // Closing all 550 enforces MaxClosedHistory = 500 ring cap
        var snapEmpty = svc.ProcessRawResponse(new ConnectionsResponse { Connections = [] }, t0 + 3000);
        Assert.Equal(ConnectionSnapshotService.MaxClosedHistory, snapEmpty.ClosedRows.Count);

        svc.ClearClosedHistory();
        var snapAfterClear = svc.ProcessRawResponse(new ConnectionsResponse { Connections = [] }, t0 + 4000);
        Assert.Empty(snapAfterClear.ClosedRows);

        svc.TrimForBackground();
        Assert.Null(svc.LastSnapshot);
    }

    [Fact]
    public void ConnectionAnalytics_FiltersSortsAndAggregatesAcrossAllFourDimensions()
    {
        var nowUtc = new DateTimeOffset(2026, 12, 1, 10, 5, 0, TimeSpan.Zero);
        var active = new List<ConnectionItem>
        {
            new()
            {
                Id = "a1",
                Start = "2026-12-01T10:04:00Z", // 60s
                Download = 5_000,
                Upload = 1_000,
                DownloadRate = 800,
                UploadRate = 200,
                Rule = "GEOSITE · youtube",
                Chains = ["HK-01", AppConstants.AutoGroup],
                Metadata = new ConnectionMetadata { Host = "www.youtube.com", DestinationIp = "1.1.1.1", Network = "tcp", Process = "chrome.exe" }
            },
            new()
            {
                Id = "a2",
                Start = "2026-12-01T10:00:00Z", // 300s
                Download = 1_000,
                Upload = 3_000,
                DownloadRate = 100,
                UploadRate = 900,
                Rule = "GEOSITE · cn",
                Chains = ["DIRECT"],
                Metadata = new ConnectionMetadata { Host = "www.baidu.com", DestinationIp = "2.2.2.2", Network = "udp", Process = "wechat.exe" }
            }
        };
        var closed = new List<ConnectionItem>
        {
            new()
            {
                Id = "c3",
                Start = "2026-12-01T10:01:00Z",
                ClosedAtUnixMs = new DateTimeOffset(2026, 12, 1, 10, 2, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                Download = 4_000,
                Upload = 0,
                Rule = "GEOSITE · youtube",
                Chains = ["HK-01", AppConstants.AutoGroup],
                Metadata = new ConnectionMetadata { Host = "www.youtube.com", DestinationIp = "1.1.1.1", Network = "tcp", Process = "chrome.exe" }
            }
        };

        // Outbound filter matches leaf or group
        Assert.True(ConnectionAnalytics.MatchesFilters(active[0], "", "", "", "HK-01"));
        Assert.True(ConnectionAnalytics.MatchesFilters(active[0], "", "", "", AppConstants.AutoGroup));
        Assert.False(ConnectionAnalytics.MatchesFilters(active[1], "", "", "", "HK-01"));

        // Sorting modes
        Assert.Equal("a1", ConnectionAnalytics.SortConnections(active, "downRate", true, nowUtc)[0].Id);
        Assert.Equal("a2", ConnectionAnalytics.SortConnections(active, "upRate", true, nowUtc)[0].Id);
        Assert.Equal("a2", ConnectionAnalytics.SortConnections(active, "duration", true, nowUtc)[0].Id);
        Assert.Equal("a1", ConnectionAnalytics.SortConnections(active, "duration", false, nowUtc)[0].Id);

        // 4-dimension aggregation across active + closed (total bytes = 6000 + 4000 + 4000 = 14000)
        var byOutbound = ConnectionAnalytics.AggregateWithCounts(active, closed, includeClosed: true, "outbound", "", "", "", "").Groups;
        Assert.Equal(2, byOutbound.Count);
        Assert.Equal("HK-01", byOutbound[0].Key);
        Assert.Equal(2, byOutbound[0].ConnectionCount);
        Assert.Equal(1, byOutbound[0].ActiveCount);
        Assert.Equal(9_000, byOutbound[0].Download);
        Assert.Equal(1_000, byOutbound[0].Upload);
        Assert.Equal(800, byOutbound[0].DownloadRate);
        Assert.InRange(byOutbound[0].TrafficShare, 10_000.0 / 14_000.0 - 0.001, 10_000.0 / 14_000.0 + 0.001);

        var byHost = ConnectionAnalytics.AggregateWithCounts(active, closed, includeClosed: true, "host", "", "", "", "").Groups;
        Assert.Equal("www.youtube.com", byHost[0].Key);

        var byRule = ConnectionAnalytics.AggregateWithCounts(active, closed, includeClosed: true, "rule", "", "", "", "").Groups;
        Assert.Equal("GEOSITE · youtube", byRule[0].Key);

        var byProc = ConnectionAnalytics.AggregateWithCounts(active, closed, includeClosed: true, "process", "", "", "", "").Groups;
        Assert.Equal("chrome.exe", byProc[0].Key);

        // Active-only scope excludes c3
        var activeOnly = ConnectionAnalytics.AggregateWithCounts(active, closed, includeClosed: false, "outbound", "", "", "", "").Groups;
        Assert.Equal(1, activeOnly[0].ConnectionCount);
    }

    [Fact]
    public async Task AddQuickLocalRuleAsync_SupportsDomainIpProcessAndDeduplicatesAcrossTargets()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-quick-rule-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var ctrl = new DartController(tempRoot);

            // 1. Add domain suffix -> direct, then re-categorize to proxy (deduplicates across targets!)
            var s1 = await ctrl.AddQuickLocalRuleAsync("domain_suffix", "API.GitHub.COM.", "direct");
            Assert.Contains("DOMAIN-SUFFIX", s1);
            Assert.Contains("api.github.com", s1);
            Assert.Single(ctrl.Store.ListLocalRules(), r => r.Id == "quick-domain_suffix-direct");

            await ctrl.AddQuickLocalRuleAsync("domain_suffix", "api.github.com", "proxy");
            Assert.DoesNotContain(ctrl.Store.ListLocalRules(), r => r.Id == "quick-domain_suffix-direct");
            var domProxy = Assert.Single(ctrl.Store.ListLocalRules(), r => r.Id == "quick-domain_suffix-proxy");
            Assert.Equal(["api.github.com"], domProxy.Values);

            // 2. IPv4 & IPv6 auto-append /32 and /128
            await ctrl.AddQuickLocalRuleAsync("ip_cidr", "8.8.8.8", "direct");
            await ctrl.AddQuickLocalRuleAsync("ip_cidr", "2001:4860:4860::8888", "direct");
            var ipDirect = Assert.Single(ctrl.Store.ListLocalRules(), r => r.Id == "quick-ip_cidr-direct");
            Assert.Contains("8.8.8.8/32", ipDirect.Values);
            Assert.Contains("2001:4860:4860::8888/128", ipDirect.Values);

            // 3. Process name extracts filename cleanly
            await ctrl.AddQuickLocalRuleAsync("process_name", @"C:\Program Files\Steam\steam.exe", "direct");
            var procDirect = Assert.Single(ctrl.Store.ListLocalRules(), r => r.Id == "quick-process_name-direct");
            Assert.Equal(["steam.exe"], procDirect.Values);

            // Verify LocalRulesEngine compiles all quick rules into valid Clash rule lines
            var lines = LocalRulesEngine.BuildRuleLines(ctrl.Store.ListLocalRules());
            Assert.Contains($"DOMAIN-SUFFIX,api.github.com,{AppConstants.ProxyGroup}", lines);
            Assert.Contains("IP-CIDR,8.8.8.8/32,DIRECT", lines);
            Assert.Contains("IP-CIDR6,2001:4860:4860::8888/128,DIRECT", lines);
            Assert.Contains("PROCESS-NAME,steam.exe,DIRECT", lines);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DnsRecordFilter_ClassifiesSourcesAndFiltersBySourceTypeAndQuery()
    {
        var records = new List<DnsRecordItem>
        {
            new() { Id = 1, Domain = "www.youtube.com", Qtype = "A", Source = "fake-ip", Upstream = "fake-ip", Answers = ["198.18.1.196"] },
            new() { Id = 2, Domain = "api.github.com", Qtype = "A", Source = "fakeip", Upstream = "fake-ip", Answers = ["198.18.1.197"] },
            new() { Id = 3, Domain = "ad.doubleclick.net", Qtype = "HTTPS", Source = "suppressed", Upstream = "fake-ip" },
            new() { Id = 4, Domain = "www.baidu.com", Qtype = "A", Source = "direct", Upstream = "223.5.5.5", Answers = ["180.101.50.242"] },
            new() { Id = 5, Domain = "www.taobao.com", Qtype = "A", Source = "cache", Upstream = "223.5.5.5", Answers = ["140.205.94.189"] },
            new() { Id = 6, Domain = "my.local", Qtype = "A", Source = "hosts", Answers = ["192.168.1.10"] },
            new() { Id = 7, Domain = "bad.invalid", Qtype = "A", Source = "error", Upstream = "223.5.5.5" }
        };

        Assert.Equal([1L, 2L, 3L], records.Where(r => DnsRecordItem.MatchesFilter(r, "", "fake-ip", "")).Select(r => r.Id).ToList());
        Assert.Equal([4L], records.Where(r => DnsRecordItem.MatchesFilter(r, "", "upstream", "A")).Select(r => r.Id).ToList());
        Assert.Equal([5L], records.Where(r => DnsRecordItem.MatchesFilter(r, "taobao", "cache", "")).Select(r => r.Id).ToList());
        Assert.Equal([6L], records.Where(r => DnsRecordItem.MatchesFilter(r, "", "hosts", "")).Select(r => r.Id).ToList());
        Assert.Equal([7L], records.Where(r => DnsRecordItem.MatchesFilter(r, "", "error", "")).Select(r => r.Id).ToList());
    }

    [Fact]
    public async Task SilentCoreUpdateCheck_DetectsNewerVersionAndClearsOnceUpdated()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-core-upd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var serverTask = Task.Run(async () =>
        {
            const string payload = """{"tag_name":"v0.14.0","html_url":"https://github.com/blakebill/fletch/releases/tag/v0.14.0"}""";
            var bodyBytes = Encoding.UTF8.GetBytes(payload);
            var headerBytes = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: application/json\r\n" +
                $"Content-Length: {bodyBytes.Length}\r\n" +
                "Connection: close\r\n\r\n");

            for (var handled = 0; handled < 3; handled++)
            {
                using var client = await listener.AcceptTcpClientAsync(cts.Token);
                using var stream = client.GetStream();
                var reqBuf = new byte[4096];
                var totalRead = 0;
                while (totalRead < reqBuf.Length)
                {
                    var n = await stream.ReadAsync(reqBuf.AsMemory(totalRead), cts.Token);
                    if (n == 0) break;
                    totalRead += n;
                    if (Encoding.ASCII.GetString(reqBuf, 0, totalRead).Contains("\r\n\r\n", StringComparison.Ordinal))
                        break;
                }
                await stream.WriteAsync(headerBytes, cts.Token);
                await stream.WriteAsync(bodyBytes, cts.Token);
                await stream.FlushAsync(cts.Token);
                client.Client.Shutdown(SocketShutdown.Send);
                while (await stream.ReadAsync(reqBuf, cts.Token) > 0) { }
            }
        }, cts.Token);

        try
        {
            using var ctrl = new DartController(tempRoot, bundledBinDirectory: Path.Combine(tempRoot, "empty-bin"));
            var url = $"http://127.0.0.1:{port}/releases/latest";

            var newer = await ctrl.Updates.CheckFletchCoreUpdateAsync(
                "0.13.0", 0, cts.Token, overrideReleaseApiUrl: url);
            Assert.True(newer.HasUpdate);
            Assert.Equal("0.14.0", newer.LatestVersion);

            var upToDate = await ctrl.Updates.CheckFletchCoreUpdateAsync(
                "0.14.0", 0, cts.Token, overrideReleaseApiUrl: url);
            Assert.False(upToDate.HasUpdate);

            // Empty current version reports an update (fresh install needed)
            var noVer = await ctrl.Updates.CheckFletchCoreUpdateAsync(
                null, 0, cts.Token, overrideReleaseApiUrl: url);
            Assert.True(noVer.HasUpdate);

            // Controller badge state reflects newer version, auto-clears once current version catches up or core is missing
            var stateEvents = 0;
            ctrl.StateChanged += () => stateEvents++;
            ctrl.RecordDetectedCoreUpdate(newer.LatestVersion, "0.13.0");
            Assert.Equal(1, stateEvents);
            Assert.Equal("0.14.0", ctrl.GetAvailableCoreUpdateVersion("0.13.0"));
            Assert.Null(ctrl.GetAvailableCoreUpdateVersion("0.14.0"));
            Assert.Null(ctrl.GetAvailableCoreUpdateVersion(null));

            // Silent check clears detected update when no Fletch binary is installed
            await ctrl.CheckCoreUpdateSilentlyAsync(skipInitialDelay: true, overrideReleaseApiUrl: url, ct: cts.Token);
            Assert.Null(ctrl.GetAvailableCoreUpdateVersion("0.13.0"));

            await serverTask;
        }
        finally
        {
            try { listener.Stop(); } catch { }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CustomNodes_CrudBatchImportMergeBackupAndConfigBuild()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-custom-nodes-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            // 1. Batch parser handles socks5://, http(s)://, host:port:user:pass shorthand, and ss://
            const string batch = """
                socks5://user1:pass1@1.2.3.4:1080#US-Home-Socks
                https://user2:pass2@5.6.7.8:8443#JP-Res-Https
                9.9.9.9:10800:alice:sec:ret
                ss://YWVzLTI1Ni1nY206bXlwYXNz@10.20.30.40:8388#My-SS
                """;
            var parsed = ShareLinkParser.ParseCustomNodeBatchInput(batch, "socks5");
            Assert.Equal(4, parsed.Count);
            Assert.Equal("socks5", parsed[0].Type);
            Assert.Equal("US-Home-Socks", parsed[0].Name);
            Assert.Equal("user1", parsed[0].Username);
            Assert.Equal("pass1", parsed[0].Password);

            Assert.Equal("http", parsed[1].Type);
            Assert.True(parsed[1].Tls);
            Assert.Equal("JP-Res-Https", parsed[1].Name);

            Assert.Equal("socks5", parsed[2].Type);
            Assert.Equal("9.9.9.9", parsed[2].Server);
            Assert.Equal(10800, parsed[2].Port);
            Assert.Equal("alice", parsed[2].Username);
            Assert.Equal("sec:ret", parsed[2].Password);

            Assert.Equal("ss", parsed[3].Type);
            Assert.Equal("My-SS", parsed[3].Name);

            using var ctrl = new DartController(tempRoot);
            var imported = await ctrl.ImportCustomNodesAsync(batch, "socks5");
            Assert.Equal(4, imported.Count);

            // 2. Standalone custom-node-only mode builds valid config with zero subscriptions
            var (standaloneProfile, standaloneBuilt) = await ctrl.BuildCurrentConfigInternalAsync();
            Assert.Equal(DartController.CustomOnlyProfileId, standaloneProfile.Id);
            Assert.Equal(4, standaloneBuilt.GeneratedNodes);
            Assert.Contains("type: socks5", standaloneBuilt.Yaml);
            Assert.Contains("type: http", standaloneBuilt.Yaml);
            Assert.Contains("US-Home-Socks", standaloneBuilt.Yaml);
            Assert.Contains("JP-Res-Https", standaloneBuilt.Yaml);

            // 3. Adding a subscription merges custom nodes at the top without losing them on subscription save/update
            var subYaml = """
                proxies:
                  - name: US-Home-Socks
                    type: trojan
                    server: sub1.example.com
                    port: 443
                    password: subpw
                  - name: Sub-HK-01
                    type: trojan
                    server: sub2.example.com
                    port: 443
                    password: subpw
                proxy-groups:
                  - name: AI
                    type: select
                    proxies:
                      - Sub-HK-01
                rules:
                  - DOMAIN-SUFFIX,openai.com,AI
                  - MATCH,DIRECT
                """;
            var savedSub = await ctrl.AddSubscriptionAsync("Airport", subYaml);
            Assert.Equal(2, savedSub.NodeCount);

            var displayNodes = await ctrl.GetAllDisplayNodesAsync();
            Assert.Equal(6, displayNodes.Count);
            // Subscription node keeps its original name; colliding custom node is cleanly suffixed while rendering first
            Assert.Equal("US-Home-Socks 2", displayNodes[0].Name);
            Assert.False(string.IsNullOrEmpty(displayNodes[0].CustomNodeId));
            Assert.Contains(displayNodes, n => n.Name == "US-Home-Socks" && string.IsNullOrEmpty(n.CustomNodeId));

            // Select policy groups expose custom nodes automatically
            var groups = await ctrl.GetPolicyGroupsViewAsync();
            var aiGroup = Assert.Single(groups, g => g.Name == "AI");
            Assert.Contains("US-Home-Socks 2", aiGroup.Choices);
            Assert.Contains("US-Home-Socks", aiGroup.Choices);
            Assert.Contains("JP-Res-Https", aiGroup.Choices);

            // Empty custom node name must be rejected (no auto-generation)
            Assert.Throws<ArgumentException>(() => AppStore.ValidateAndNormalizeCustomNode(new CustomNodeRecord
            {
                Node = new ProxyNode { Name = "   ", Type = "socks5", Server = "1.2.3.4", Port = 1080 }
            }));

            // Dashboard available-nodes summary reflects actual session reachability (not Smart region data)
            var stoppedSummary = ctrl.GetAvailableNodesSummary(displayNodes, running: false);
            Assert.False(stoppedSummary.Ready);
            Assert.Equal(6, stoppedSummary.Total);

            // Partial probe (only 2 of 6 probed) stays not-ready so Smart-subset counts never flash
            ctrl.Api.RecordSessionDelayForTest(displayNodes[0].Name, 45);
            ctrl.Api.RecordSessionDelayForTest(displayNodes[1].Name, null);
            var partialSummary = ctrl.GetAvailableNodesSummary(displayNodes, running: true);
            Assert.False(partialSummary.Ready);

            // Once all routable nodes have been probed, reachable count matches every reachable node regardless of Smart
            ctrl.Api.RecordSessionDelayForTest(displayNodes[2].Name, 80);
            ctrl.Api.RecordSessionDelayForTest(displayNodes[3].Name, 120);
            ctrl.Api.RecordSessionDelayForTest(displayNodes[4].Name, null);
            ctrl.Api.RecordSessionDelayForTest(displayNodes[5].Name, 60);
            var fullSummary = ctrl.GetAvailableNodesSummary(displayNodes, running: true);
            Assert.True(fullSummary.Ready);
            Assert.Equal(4, fullSummary.Reachable);
            Assert.Equal(6, fullSummary.Total);

            // Edit a custom node and verify rename + persistence
            var toEdit = ctrl.Store.GetCustomNode(imported[0].Id)!;
            toEdit.Node.Name = "US-Home-Edited";
            toEdit.Node.Port = 2080;
            var edited = await ctrl.SaveCustomNodeAsync(toEdit);
            Assert.Equal("US-Home-Edited", edited.Node.Name);
            Assert.Equal(2080, edited.Node.Port);

            // 4. Backup & restore round-trips CustomNodes cleanly
            var backupPath = Path.Combine(tempRoot, "backup.json");
            ctrl.Backups.ExportBackup(backupPath);
            var summary = ctrl.Backups.SelectBackupFile(backupPath);
            Assert.Equal(4, summary.CustomNodes);

            await ctrl.RemoveCustomNodeAsync(imported[0].Id);
            Assert.Equal(3, ctrl.Store.ListCustomNodes().Count);

            ctrl.Backups.RestoreSelectedBackup(summary.Token);
            var restoredCustom = ctrl.Store.ListCustomNodes();
            Assert.Equal(4, restoredCustom.Count);
            Assert.Contains(restoredCustom, c => c.Node.Name == "US-Home-Edited" && c.Node.Port == 2080);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FileUtils_TryNormalizeSafeOpenTarget_AllowsOnlyHttpsHttpAndExistingLocalDirectories()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-safeopen-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var tempExe = Path.Combine(tempDir, "dummy.exe");
        File.WriteAllText(tempExe, "placeholder");
        try
        {
            Assert.True(FileUtils.TryNormalizeSafeOpenTarget("https://github.com/example/releases/tag/v3.0.0", out var httpsUri));
            Assert.Equal("https://github.com/example/releases/tag/v3.0.0", httpsUri);

            Assert.True(FileUtils.TryNormalizeSafeOpenTarget("http://example.com/docs", out var httpUri));
            Assert.Equal("http://example.com/docs", httpUri);

            Assert.True(FileUtils.TryNormalizeSafeOpenTarget(tempDir, out var resolvedDir));
            Assert.Equal(Path.GetFullPath(tempDir), resolvedDir);

            Assert.False(FileUtils.TryNormalizeSafeOpenTarget(null, out _));
            Assert.False(FileUtils.TryNormalizeSafeOpenTarget("   ", out _));
            Assert.False(FileUtils.TryNormalizeSafeOpenTarget(Path.Combine(tempDir, "missing-dir"), out _));
            Assert.False(FileUtils.TryNormalizeSafeOpenTarget(tempExe, out _));
            Assert.False(FileUtils.TryNormalizeSafeOpenTarget("file:///C:/Windows/System32/calc.exe", out _));
            Assert.False(FileUtils.TryNormalizeSafeOpenTarget(@"\\server\share\folder", out _));
            Assert.False(FileUtils.TryNormalizeSafeOpenTarget("javascript:alert(1)", out _));
            Assert.False(FileUtils.TryNormalizeSafeOpenTarget("ms-msdt:/id", out _));
            Assert.False(FileUtils.TryNormalizeSafeOpenTarget("cmd://test", out _));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task UiConsistency_D08MetadataReread_RevisionSignatureAndNodeFingerprintSameMillisecondEdits()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-ui-d08-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var ctrl = new DartController(tempRoot, bundledBinDirectory: Path.Combine(tempRoot, "empty-bin"));
            const string yamlV1 = """
                proxies:
                  - name: HK-01
                    type: ss
                    server: hk1.example.com
                    port: 8388
                    cipher: aes-256-gcm
                    password: pw1
                rules:
                  - MATCH,DIRECT
                """;
            const string yamlV2 = """
                proxies:
                  - name: HK-01
                    type: ss
                    server: hk1.example.com
                    port: 8388
                    cipher: aes-256-gcm
                    password: pw2
                  - name: JP-01
                    type: ss
                    server: jp1.example.com
                    port: 8388
                    cipher: aes-256-gcm
                    password: pw2
                rules:
                  - MATCH,DIRECT
                """;
            const string yamlDraft = """
                proxies:
                  - name: SG-Draft
                    type: ss
                    server: sg.example.com
                    port: 8388
                    cipher: aes-256-gcm
                    password: draft
                rules:
                  - MATCH,DIRECT
                """;

            var created = await ctrl.AddSubscriptionAsync("SubA", yamlV1);
            var meta0 = ctrl.Store.GetSubscriptionMetadata(created.Id);
            Assert.NotNull(meta0);
            Assert.False(meta0!.UpdateViaProxy);

            // 1. Toggling UpdateViaProxy + changing URL increments MetadataRevision & SourceRevision, keeps ContentRevision
            await ctrl.UpdateSubscriptionMetadataAsync(created.Id, "SubA", "https://example.com/sub.yaml", 60, updateViaProxy: true);
            var meta1 = ctrl.Store.GetSubscriptionMetadata(created.Id);
            Assert.NotNull(meta1);
            Assert.True(meta1!.UpdateViaProxy);
            Assert.Equal(60, meta1.AutoUpdateMinutes);
            Assert.Equal("https://example.com/sub.yaml", meta1.Url);
            Assert.True(meta1.MetadataRevision > meta0.MetadataRevision);
            Assert.True(meta1.SourceRevision > meta0.SourceRevision);
            Assert.Equal(meta0.ContentRevision, meta1.ContentRevision);

            // 2. Dialog re-read preserves UpdateViaProxy on subsequent rename-only update
            var latestForDialog = ctrl.Store.GetSubscriptionMetadata(created.Id)!;
            await ctrl.UpdateSubscriptionMetadataAsync(
                latestForDialog.Id, "SubA-Renamed", latestForDialog.Url, latestForDialog.AutoUpdateMinutes, latestForDialog.UpdateViaProxy);
            var meta2 = ctrl.Store.GetSubscriptionMetadata(created.Id)!;
            Assert.Equal("SubA-Renamed", meta2.Name);
            Assert.True(meta2.UpdateViaProxy);
            Assert.True(meta2.MetadataRevision > meta1.MetadataRevision);
            Assert.Equal(meta1.SourceRevision, meta2.SourceRevision);

            // 3. Raw editor optimistic conflict detection via expectedConfigHash + deliberate overwrite preserves UpdateViaProxy
            var openHash = meta2.ConfigHash;
            var bgUpdated = await ctrl.SaveRawSubscriptionContentAsync(created.Id, yamlV2);
            Assert.NotEqual(openHash, bgUpdated.ConfigHash);
            Assert.True(bgUpdated.ContentRevision > meta2.ContentRevision);

            await Assert.ThrowsAsync<ProfileVersionConflictException>(() =>
                ctrl.SaveRawSubscriptionContentAsync(created.Id, yamlDraft, expectedConfigHash: openHash));
            Assert.Equal(2, ctrl.Store.GetSubscriptionMetadata(created.Id)!.NodeCount);

            var refreshedHash = ctrl.Store.GetSubscriptionMetadata(created.Id)!.ConfigHash;
            var overwritten = await ctrl.SaveRawSubscriptionContentAsync(created.Id, yamlDraft, expectedConfigHash: refreshedHash);
            Assert.Equal(1, overwritten.NodeCount);
            Assert.True(ctrl.Store.GetSubscriptionMetadata(created.Id)!.UpdateViaProxy);

            // 4. Deleting profile causes subsequent UpdateSubscriptionMetadataAsync to fail cleanly
            Assert.True(await ctrl.RemoveSubscriptionAsync(created.Id));
            await Assert.ThrowsAsync<KeyNotFoundException>(() =>
                ctrl.UpdateSubscriptionMetadataAsync(created.Id, "Ghost", "", 0, false));

            // 5. Same-millisecond custom node edits to password/UUID/SNI/TLS/transport produce distinct Fingerprints.NodeFingerprint
            ProxyNode MakeVless(string uuid, string? sni, bool? tls, string? net, string wsPath) => new()
            {
                Name = "Local-VLESS",
                Type = "vless",
                Server = "edge.example.com",
                Port = 443,
                Uuid = uuid,
                Servername = sni,
                Tls = tls,
                Network = net,
                WsOpts = net == "ws" ? new WsOptions { Path = wsPath } : null
            };
            var fpBase = ModelFingerprints.NodeFingerprint(MakeVless("11111111-1111-1111-1111-111111111111", "a.example.com", true, "ws", "/v1"));
            var fpUuid = ModelFingerprints.NodeFingerprint(MakeVless("22222222-2222-2222-2222-222222222222", "a.example.com", true, "ws", "/v1"));
            var fpSni = ModelFingerprints.NodeFingerprint(MakeVless("11111111-1111-1111-1111-111111111111", "b.example.com", true, "ws", "/v1"));
            var fpTls = ModelFingerprints.NodeFingerprint(MakeVless("11111111-1111-1111-1111-111111111111", "a.example.com", false, "ws", "/v1"));
            var fpNet = ModelFingerprints.NodeFingerprint(MakeVless("11111111-1111-1111-1111-111111111111", "a.example.com", true, "tcp", "/v1"));
            var fpPath = ModelFingerprints.NodeFingerprint(MakeVless("11111111-1111-1111-1111-111111111111", "a.example.com", true, "ws", "/v2"));
            Assert.Equal(6, new HashSet<string>(StringComparer.Ordinal) { fpBase, fpUuid, fpSni, fpTls, fpNet, fpPath }.Count);

            var ss1 = ModelFingerprints.NodeFingerprint(new ProxyNode { Name = "SS", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-256-gcm", Password = "secret-a" });
            var ss2 = ModelFingerprints.NodeFingerprint(new ProxyNode { Name = "SS", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-256-gcm", Password = "secret-b" });
            Assert.NotEqual(ss1, ss2);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task UiConsistency_CoreRuntimeStatusContract_StoppedPendingStartSyncedAndRecoveryRequired()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-ui-status-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var ctrl = new DartController(tempRoot, bundledBinDirectory: Path.Combine(tempRoot, "empty-bin"));

            // 1. Fresh stopped state starts as stopped / synced
            var stInit = await ctrl.GetRuntimeStatusAsync();
            Assert.False(stInit.Running);
            Assert.Equal("stopped", stInit.RuntimeState);
            Assert.Equal("synced", stInit.ConsistencyState);
            Assert.Null(stInit.ConsistencyMessage);

            // 2. Saving a subscription while stopped marks saved-pending-start
            const string yaml = """
                proxies:
                  - name: Status-Node
                    type: socks5
                    server: 127.0.0.1
                    port: 1081
                rules:
                  - MATCH,DIRECT
                """;
            var sub = await ctrl.AddSubscriptionAsync("StatusSub", yaml);
            var stPending = await ctrl.GetRuntimeStatusAsync();
            Assert.False(stPending.Running);
            Assert.Equal("stopped", stPending.RuntimeState);
            Assert.Equal("saved-pending-start", stPending.ConsistencyState);

            // 3. Running core reports running / synced with applied profile & hash metadata
            ctrl.AttachMockRunningCoreForTest(apiPort: 29099, initTopology: true);
            var stRunning = await ctrl.GetRuntimeStatusAsync();
            Assert.Equal("running", stRunning.RuntimeState);
            Assert.Equal("synced", stRunning.ConsistencyState);
            Assert.Equal(sub.Id, stRunning.AppliedProfileId);
            Assert.Equal(sub.ConfigHash, stRunning.AppliedConfigHash);
            Assert.True(stRunning.CoreGeneration > 0);
            Assert.Null(stRunning.ConsistencyMessage);

            // 4. Exhausted startup recovery transaction surfaces recovery-required with non-empty ConsistencyMessage
            var tx = ctrl.Transactions.Begin("ActivateProfile", sub.Id, sub.Id, "other", "Prepared");
            Assert.True(ctrl.Transactions.TryIncrementRetry(tx.TransactionId, 2));
            Assert.True(ctrl.Transactions.TryIncrementRetry(tx.TransactionId, 2));
            await ctrl.ReconcileStartupConsistencyAsync();

            var stRecovery = await ctrl.GetRuntimeStatusAsync();
            Assert.Equal("recovery-required", stRecovery.ConsistencyState);
            Assert.False(string.IsNullOrWhiteSpace(stRecovery.ConsistencyMessage));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task UiConsistency_CoordinatedRuleAndCustomNodeMutations_GuardFailuresAndPreserveAuthoritativeState()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-ui-rules-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var ctrl = new DartController(tempRoot, bundledBinDirectory: Path.Combine(tempRoot, "empty-bin"));
            var stateChangedCount = 0;
            ctrl.StateChanged += () => Interlocked.Increment(ref stateChangedCount);

            // 1. Coordinated SaveLocalRuleAsync & RemoveLocalRuleAsync update revisions and raise StateChanged
            var revBefore = ctrl.Store.LocalRulesRevision;
            var savedRule = await ctrl.SaveLocalRuleAsync(new LocalRuleRecord
            {
                Id = "ui-rule-1",
                Name = "Work Domains",
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = "proxy",
                Values = ["example.org"],
                Enabled = true
            });
            Assert.True(ctrl.Store.LocalRulesRevision > revBefore);
            Assert.True(Volatile.Read(ref stateChangedCount) >= 1);
            Assert.Equal("saved-pending-start", (await ctrl.GetRuntimeStatusAsync()).ConsistencyState);

            // 2. Locked config.json during local-rule toggle leaves authoritative Store.Enabled untouched for UI revert
            using (new FileStream(ctrl.Store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var copy = ctrl.Store.ListLocalRules().Single(r => r.Id == savedRule.Id);
                copy.Enabled = false;
                var ex = await Assert.ThrowsAnyAsync<Exception>(() => ctrl.SaveLocalRuleAsync(copy));
                Assert.True(ex is IOException or UnauthorizedAccessException, $"Unexpected exception: {ex}");
            }
            Assert.True(ctrl.Store.ListLocalRules().Single(r => r.Id == savedRule.Id).Enabled);

            Assert.True(await ctrl.RemoveLocalRuleAsync(savedRule.Id));
            Assert.Empty(ctrl.Store.ListLocalRules());
            Assert.False(await ctrl.RemoveLocalRuleAsync(savedRule.Id));

            // 3. Coordinated SaveRemoteRuleSetAsync & RemoveRemoteRuleSetAsync bump MetadataRevision / SourceRevision cleanly
            var crs1 = await ctrl.SaveRemoteRuleSetAsync(new HydratedCustomRuleSet
            {
                Id = "ui-crs-1",
                Name = "Remote Set",
                Url = "https://example.com/rules-v1.yaml",
                Target = "proxy",
                Enabled = true,
                Rules = ["DOMAIN-SUFFIX,a.example.com,DIRECT"]
            });
            var crs2 = await ctrl.SaveRemoteRuleSetAsync(new HydratedCustomRuleSet
            {
                Id = crs1.Id,
                Name = "Remote Set Edited",
                Url = "https://example.com/rules-v2.yaml",
                Target = "direct",
                Enabled = false,
                Rules = crs1.Rules
            });
            Assert.True(crs2.MetadataRevision > crs1.MetadataRevision);
            Assert.True(crs2.SourceRevision > crs1.SourceRevision);
            Assert.False(crs2.Enabled);
            Assert.True(await ctrl.RemoveRemoteRuleSetAsync(crs1.Id));
            Assert.Empty(ctrl.Store.ListCustomRuleSets());
            Assert.False(await ctrl.RemoveRemoteRuleSetAsync(crs1.Id));

            // 4. Locked config.json during custom-node toggle leaves authoritative Store.GetCustomNode(id).Enabled untouched
            var customNode = await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
            {
                Enabled = true,
                Node = new ProxyNode { Name = "Local-Socks", Type = "socks5", Server = "127.0.0.1", Port = 1080 }
            });
            using (new FileStream(ctrl.Store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var cur = ctrl.Store.GetCustomNode(customNode.Id)!;
                cur.Enabled = false;
                var ex = await Assert.ThrowsAnyAsync<Exception>(() => ctrl.SaveCustomNodeAsync(cur));
                Assert.True(ex is IOException or UnauthorizedAccessException, $"Unexpected exception: {ex}");
            }
            Assert.True(ctrl.Store.GetCustomNode(customNode.Id)!.Enabled);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UiConsistency_FormatConsistencyState_MapsAllEnumValuesForDashboard()
    {
        Assert.Equal("synced", DartController.FormatConsistencyState(RuntimeConsistencyState.Synced));
        Assert.Equal("applying", DartController.FormatConsistencyState(RuntimeConsistencyState.Applying));
        Assert.Equal("saved-pending-start", DartController.FormatConsistencyState(RuntimeConsistencyState.SavedPendingStart));
        Assert.Equal("saved-not-applied", DartController.FormatConsistencyState(RuntimeConsistencyState.SavedNotApplied));
        Assert.Equal("rolled-back", DartController.FormatConsistencyState(RuntimeConsistencyState.RolledBack));
        Assert.Equal("recovery-required", DartController.FormatConsistencyState(RuntimeConsistencyState.RecoveryRequired));
        Assert.Equal("unknown", DartController.FormatConsistencyState(RuntimeConsistencyState.Unknown));
        Assert.Equal("unknown", DartController.FormatConsistencyState((RuntimeConsistencyState)999));
        Assert.Equal("healthy", DartController.FormatRecoveryHealthState(RecoveryHealthState.Healthy));
        Assert.Equal("recovery-required", DartController.FormatRecoveryHealthState(RecoveryHealthState.RecoveryRequired));
        Assert.Equal("unknown", DartController.FormatRecoveryHealthState(RecoveryHealthState.Unknown));
    }

    [Fact]
    public async Task UiConsistency_DashboardStatusContract_SavedNotApplied_Unknown_AndSavedPendingStart_TransitionToSyncedOnRetry()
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
                            var buf = new byte[4096];
                            var total = 0;
                            while (total < buf.Length)
                            {
                                var n = await stream.ReadAsync(buf.AsMemory(total), serverCts.Token);
                                if (n <= 0) break;
                                total += n;
                                if (Encoding.ASCII.GetString(buf, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal))
                                    break;
                            }
                            if (total == 0) return;
                            var reqText = Encoding.ASCII.GetString(buf, 0, total);
                            var firstLine = reqText.Split("\r\n", 2, StringSplitOptions.None)[0];

                            static async Task WriteRespAsync(TcpClient c, NetworkStream s, int code, string reason, string body, CancellationToken ct)
                            {
                                var bodyBytes = Encoding.UTF8.GetBytes(body);
                                var hdr = $"HTTP/1.1 {code} {reason}\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                                await s.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct);
                                if (bodyBytes.Length > 0) await s.WriteAsync(bodyBytes, ct);
                                await s.FlushAsync(ct);
                                try { c.Client.Shutdown(SocketShutdown.Send); } catch { }
                            }

                            if (firstLine.StartsWith("PUT /configs?force=true ", StringComparison.Ordinal))
                            {
                                if (Volatile.Read(ref failReload) == 1)
                                    await WriteRespAsync(client, stream, 500, "Internal Server Error", """{"message":"mock-ui-reload-500"}""", serverCts.Token);
                                else
                                    await WriteRespAsync(client, stream, 204, "No Content", "", serverCts.Token);
                                return;
                            }
                            if (firstLine.StartsWith("GET /configs ", StringComparison.Ordinal))
                            {
                                await WriteRespAsync(client, stream, 200, "OK", """{"mode":"direct"}""", serverCts.Token);
                                return;
                            }
                            await WriteRespAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-ui-retry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var ctrl = new DartController(tempRoot, bundledBinDirectory: Path.Combine(tempRoot, "empty-bin"));
            var toasts = new List<(string Message, bool IsError)>();
            var stateChanged = 0;
            ctrl.ToastRequested += (m, err) => { lock (toasts) toasts.Add((m, err)); };
            ctrl.StateChanged += () => Interlocked.Increment(ref stateChanged);

            // 1. Stopped state: saved-pending-start -> synced transition with Desired/Applied version fields
            var st0 = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.False(st0.Running);
            Assert.Equal("synced", st0.ConsistencyState);
            Assert.Equal(0, st0.AppliedConfigVersion);
            Assert.True(st0.DesiredConfigVersion >= 1);
            Assert.False(st0.HasUnappliedChanges);

            const string yaml = """
                proxies:
                  - name: UI-Retry-Node
                    type: socks5
                    server: 127.0.0.1
                    port: 1081
                rules:
                  - MATCH,DIRECT
                """;
            await ctrl.AddSubscriptionAsync("UiRetrySub", yaml, ct: serverCts.Token);
            var stPending = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("saved-pending-start", stPending.ConsistencyState);
            Assert.Equal(0, stPending.AppliedConfigVersion);
            Assert.True(stPending.DesiredConfigVersion > st0.DesiredConfigVersion);
            Assert.True(stPending.HasUnappliedChanges);

            // ApplySavedSettingsAsync while stopped bumps DesiredConfigVersion and stays saved-pending-start
            var verBeforeStoppedSettings = stPending.DesiredConfigVersion;
            var scBefore = Volatile.Read(ref stateChanged);
            ctrl.Store.UpdateSettings(s => s.DnsRemote = "https://8.8.8.8/dns-query");
            await ctrl.ApplySavedSettingsAsync(true, serverCts.Token);
            Assert.True(Volatile.Read(ref stateChanged) > scBefore);
            var stPending2 = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("saved-pending-start", stPending2.ConsistencyState);
            Assert.True(stPending2.DesiredConfigVersion > verBeforeStoppedSettings);
            Assert.Equal(0, stPending2.AppliedConfigVersion);
            Assert.True(stPending2.HasUnappliedChanges);

            // Starting / attaching core reconciles saved-pending-start -> synced
            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);
            var stSynced0 = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("running", stSynced0.RuntimeState);
            Assert.Equal("synced", stSynced0.ConsistencyState);
            Assert.True(stSynced0.AppliedConfigVersion > 0);
            Assert.Equal(stSynced0.DesiredConfigVersion, stSynced0.AppliedConfigVersion);
            Assert.False(stSynced0.HasUnappliedChanges);
            Assert.Null(stSynced0.ConsistencyMessage);

            // 2. Running state: failed reload via ApplySavedSettingsAsync(true) -> saved-not-applied -> RetryApply -> synced
            Volatile.Write(ref failReload, 1);
            ctrl.Store.UpdateSettings(s => { s.Language = "zh"; s.DnsRemote = "https://9.9.9.9/dns-query"; });
            await ctrl.ApplySavedSettingsAsync(true, serverCts.Token);

            Assert.Equal("https://9.9.9.9/dns-query", ctrl.Store.GetSettings().DnsRemote);
            var stNotAppliedZh = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("saved-not-applied", stNotAppliedZh.ConsistencyState);
            Assert.True(stNotAppliedZh.DesiredConfigVersion > stNotAppliedZh.AppliedConfigVersion);
            Assert.True(stNotAppliedZh.AppliedConfigVersion > 0);
            Assert.True(stNotAppliedZh.HasUnappliedChanges);
            Assert.Contains("已保存，未生效", stNotAppliedZh.ConsistencyMessage ?? "", StringComparison.Ordinal);
            lock (toasts) Assert.Contains(toasts, static t => t.IsError && t.Message.Contains("已保存，未生效", StringComparison.Ordinal));

            // English path (e.g. ShowTunBypassDialogAsync with EnableTun=true -> ApplySavedSettingsAsync(true))
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.TunBypassDomains = ["corp.local"]; });
            await ctrl.ApplySavedSettingsAsync(true, serverCts.Token);
            var stNotAppliedEn = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("saved-not-applied", stNotAppliedEn.ConsistencyState);
            Assert.True(stNotAppliedEn.DesiredConfigVersion > stNotAppliedEn.AppliedConfigVersion);
            Assert.True(stNotAppliedEn.HasUnappliedChanges);
            Assert.Contains("Saved, not yet applied", stNotAppliedEn.ConsistencyMessage ?? "", StringComparison.Ordinal);

            // Failed retry preserves saved-not-applied and throws for UI error toast feedback
            await Assert.ThrowsAnyAsync<Exception>(() => ctrl.RetryApplyPendingConfigAsync(serverCts.Token));
            var stStillNotApplied = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("saved-not-applied", stStillNotApplied.ConsistencyState);
            Assert.True(stStillNotApplied.HasUnappliedChanges);

            // Successful retry reconciles saved-not-applied -> synced immediately
            Volatile.Write(ref failReload, 0);
            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            var stRecovered1 = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("synced", stRecovered1.ConsistencyState);
            Assert.Equal(stRecovered1.DesiredConfigVersion, stRecovered1.AppliedConfigVersion);
            Assert.False(stRecovered1.HasUnappliedChanges);
            Assert.Null(stRecovered1.ConsistencyMessage);

            // 3. Running state: unconfirmed timeout -> unknown -> RetryApply ("Retry Sync") -> synced
            ctrl.VerifyReloadTimeoutMsForTest = 150;
            ctrl.HotReloadTestHook = (_, _, _, _) => throw new TimeoutException("simulated dashboard reload timeout");
            ctrl.Store.UpdateSettings(s => s.SmartRegions = ["HK", "JP"]);
            await ctrl.ApplySavedSettingsAsync(true, serverCts.Token);

            Assert.Equal(["HK", "JP"], ctrl.Store.GetSettings().SmartRegions);
            var stUnknown = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("unknown", stUnknown.ConsistencyState);
            Assert.True(stUnknown.DesiredConfigVersion > stUnknown.AppliedConfigVersion);
            Assert.True(stUnknown.HasUnappliedChanges);
            Assert.Contains("Saved, runtime state unknown", stUnknown.ConsistencyMessage ?? "", StringComparison.Ordinal);

            ctrl.HotReloadTestHook = null;
            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            var stRecovered2 = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("synced", stRecovered2.ConsistencyState);
            Assert.Equal(stRecovered2.DesiredConfigVersion, stRecovered2.AppliedConfigVersion);
            Assert.False(stRecovered2.HasUnappliedChanges);
            Assert.Null(stRecovered2.ConsistencyMessage);

            // 4. Non-restarting ApplySavedSettingsAsync(false) (e.g. TUN bypass saved while TUN disabled) stays synced with no error toast
            int errorToastsBefore;
            lock (toasts) errorToastsBefore = toasts.Count(static t => t.IsError);
            ctrl.Store.UpdateSettings(s => s.TunBypassDomains = ["corp.local", "nas.local"]);
            await ctrl.ApplySavedSettingsAsync(false, serverCts.Token);
            var stNoRestart = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("synced", stNoRestart.ConsistencyState);
            lock (toasts) Assert.Equal(errorToastsBefore, toasts.Count(static t => t.IsError));
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task UiConsistency_R2_DashboardDualStatusMatrix_SyncedHealthy_PendingGeoData_SimultaneousSavedNotApplied_AndJournalReadError()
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
                            var buf = new byte[4096];
                            var total = 0;
                            while (total < buf.Length)
                            {
                                var n = await stream.ReadAsync(buf.AsMemory(total), serverCts.Token);
                                if (n <= 0) break;
                                total += n;
                                if (Encoding.ASCII.GetString(buf, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal))
                                    break;
                            }
                            if (total == 0) return;
                            var reqText = Encoding.ASCII.GetString(buf, 0, total);
                            var firstLine = reqText.Split("\r\n", 2, StringSplitOptions.None)[0];

                            static async Task WriteRespAsync(TcpClient c, NetworkStream s, int code, string reason, string body, CancellationToken ct)
                            {
                                var bodyBytes = Encoding.UTF8.GetBytes(body);
                                var hdr = $"HTTP/1.1 {code} {reason}\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                                await s.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct);
                                if (bodyBytes.Length > 0) await s.WriteAsync(bodyBytes, ct);
                                await s.FlushAsync(ct);
                                try { c.Client.Shutdown(SocketShutdown.Send); } catch { }
                            }

                            if (firstLine.StartsWith("PUT /configs?force=true ", StringComparison.Ordinal))
                            {
                                if (Volatile.Read(ref failReload) == 1)
                                    await WriteRespAsync(client, stream, 500, "Internal Server Error", """{"message":"r2-mock-reload-500"}""", serverCts.Token);
                                else
                                    await WriteRespAsync(client, stream, 204, "No Content", "", serverCts.Token);
                                return;
                            }
                            if (firstLine.StartsWith("GET /configs ", StringComparison.Ordinal))
                            {
                                await WriteRespAsync(client, stream, 200, "OK", """{"mode":"rule"}""", serverCts.Token);
                                return;
                            }
                            await WriteRespAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-r2-matrix-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var ctrl = new DartController(tempRoot, bundledBinDirectory: Path.Combine(tempRoot, "empty-bin"));
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });

            const string yaml = """
                proxies:
                  - name: Matrix-Node
                    type: socks5
                    server: 127.0.0.1
                    port: 1082
                rules:
                  - MATCH,DIRECT
                """;
            await ctrl.AddSubscriptionAsync("MatrixSub", yaml, ct: serverCts.Token);
            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);

            // Row 1: Synced + Healthy -> both banners collapsed
            var st1 = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("running", st1.RuntimeState);
            Assert.Equal("synced", st1.ConfigApplyState);
            Assert.Null(st1.ConfigApplyMessage);
            Assert.False(st1.HasUnappliedChanges);
            Assert.Equal("healthy", st1.RecoveryState);
            Assert.Equal(0, st1.PendingRecoveryCount);
            Assert.Null(st1.RecoveryMessage);
            Assert.Empty(st1.PendingRecoveryItems);
            Assert.Equal("synced", st1.ConsistencyState);

            // Row 2: Synced + 1 Pending UpdateGeoData -> recovery banner only, config apply still synced
            var geoTx = ctrl.Transactions.Begin(
                "UpdateGeoData",
                resourceId: "fletch.fgd",
                previousValue: "sha256:0000000000000000000000000000000000000000000000000000000000000001",
                targetValue: "sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
                phase: "RecoveryRequired",
                targetRevision: "sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
                failureReason: "GeoData download interrupted");
            var snapRow2 = await ctrl.ReconcilePendingRecoveryAsync(serverCts.Token);
            Assert.Equal(RecoveryHealthState.RecoveryRequired, snapRow2.State);
            Assert.Equal(1, snapRow2.PendingCount);

            var st2 = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("synced", st2.ConfigApplyState);
            Assert.Null(st2.ConfigApplyMessage);
            Assert.False(st2.HasUnappliedChanges);
            Assert.Equal("recovery-required", st2.RecoveryState);
            Assert.Equal(1, st2.PendingRecoveryCount);
            Assert.False(string.IsNullOrWhiteSpace(st2.RecoveryMessage));
            var item2 = Assert.Single(st2.PendingRecoveryItems);
            Assert.Equal(geoTx.TransactionId, item2.TransactionId);
            Assert.Equal("UpdateGeoData", item2.OperationType);
            Assert.Equal("fletch.fgd", item2.ResourceId);
            Assert.True(item2.CanRetry);
            Assert.False(string.IsNullOrWhiteSpace(item2.Reason));

            // Row 3: SavedNotApplied + 1 Pending UpdateGeoData -> BOTH orthogonal states preserved on the SAME snapshot
            Volatile.Write(ref failReload, 1);
            ctrl.Store.UpdateSettings(s => s.DnsRemote = "https://9.9.9.9/dns-query");
            await ctrl.ApplySavedSettingsAsync(true, serverCts.Token);

            var st3 = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("saved-not-applied", st3.ConfigApplyState);
            Assert.True(st3.HasUnappliedChanges);
            Assert.True(st3.DesiredConfigVersion > st3.AppliedConfigVersion);
            Assert.False(string.IsNullOrWhiteSpace(st3.ConfigApplyMessage));
            Assert.Contains("Saved, not yet applied", st3.ConfigApplyMessage!, StringComparison.Ordinal);
            Assert.Equal("recovery-required", st3.RecoveryState);
            Assert.Equal(1, st3.PendingRecoveryCount);
            Assert.False(string.IsNullOrWhiteSpace(st3.RecoveryMessage));
            var item3 = Assert.Single(st3.PendingRecoveryItems);
            Assert.Equal(geoTx.TransactionId, item3.TransactionId);
            Assert.Equal("UpdateGeoData", item3.OperationType);
            Assert.True(item3.CanRetry);

            // Retrying config apply resolves ConfigApplyState -> synced WITHOUT clearing unrelated pending UpdateGeoData
            Volatile.Write(ref failReload, 0);
            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            var st3AfterApply = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("synced", st3AfterApply.ConfigApplyState);
            Assert.False(st3AfterApply.HasUnappliedChanges);
            Assert.Null(st3AfterApply.ConfigApplyMessage);
            Assert.Equal("recovery-required", st3AfterApply.RecoveryState);
            Assert.Equal(1, st3AfterApply.PendingRecoveryCount);
            Assert.Equal("UpdateGeoData", Assert.Single(st3AfterApply.PendingRecoveryItems).OperationType);

            // Non-retryable pending item surfaces CanRetry=false cleanly (for Details-only UI action mode)
            var unknownOpTx = ctrl.Transactions.Begin(
                "FutureOperation", resourceId: "custom-res", targetValue: "v2", phase: "RecoveryRequired",
                failureReason: "Unsupported operation");
            ctrl.Transactions.Complete(geoTx.TransactionId);
            await ctrl.ReconcilePendingRecoveryAsync(serverCts.Token);
            var stNonRetry = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("recovery-required", stNonRetry.RecoveryState);
            var nonRetryItem = Assert.Single(stNonRetry.PendingRecoveryItems);
            Assert.Equal("FutureOperation", nonRetryItem.OperationType);
            Assert.False(nonRetryItem.CanRetry);
            ctrl.Transactions.Complete(unknownOpTx.TransactionId);

            // Row 4: JournalReadError via SimulatedReadFaultForTest -> RecoveryState="unknown", recovers to "healthy" once cleared
            ctrl.Transactions.SimulatedReadFaultForTest = () => new IOException("simulated journal read lock");
            var unknownSnap = await ctrl.ReconcilePendingRecoveryAsync(serverCts.Token);
            Assert.Equal(RecoveryHealthState.Unknown, unknownSnap.State);
            Assert.False(string.IsNullOrWhiteSpace(unknownSnap.JournalError));

            var st4 = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("synced", st4.ConfigApplyState);
            Assert.Equal("unknown", st4.RecoveryState);
            Assert.Equal(0, st4.PendingRecoveryCount);
            Assert.Empty(st4.PendingRecoveryItems);
            Assert.False(string.IsNullOrWhiteSpace(st4.RecoveryMessage));
            Assert.Contains("simulated journal read lock", st4.RecoveryMessage!, StringComparison.OrdinalIgnoreCase);

            ctrl.Transactions.SimulatedReadFaultForTest = null;
            var healedSnap = await ctrl.ReconcilePendingRecoveryAsync(serverCts.Token);
            Assert.Equal(RecoveryHealthState.Healthy, healedSnap.State);
            Assert.Null(healedSnap.JournalError);

            var stHealed = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("synced", stHealed.ConfigApplyState);
            Assert.Equal("healthy", stHealed.RecoveryState);
            Assert.Equal(0, stHealed.PendingRecoveryCount);
            Assert.Null(stHealed.RecoveryMessage);
            Assert.Empty(stHealed.PendingRecoveryItems);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LivePollingStateTracker_BackoffScalesToCapAndResetsOnSuccess()
    {
        var tracker = new LivePollingStateTracker();
        var connBase = TimeSpan.FromSeconds(1.0);
        var dnsBase = TimeSpan.FromSeconds(2.5);

        Assert.False(tracker.HasFailure);
        Assert.Equal(0, tracker.ConsecutiveFailures);
        Assert.Null(tracker.LastErrorMessage);
        Assert.Null(tracker.LastSuccessUtc);
        Assert.Equal(TimeSpan.FromSeconds(1.0), tracker.ComputePollInterval(connBase, isLowPower: false));
        Assert.Equal(TimeSpan.FromSeconds(2.0), tracker.ComputePollInterval(connBase, isLowPower: true));

        // Consecutive failures double up to the 15s cap
        tracker.RecordFailure(new TimeoutException("Controller API GET /connections timed out after 6000ms."));
        Assert.True(tracker.HasFailure);
        Assert.Equal(1, tracker.ConsecutiveFailures);
        Assert.Equal(TimeSpan.FromSeconds(2.0), tracker.ComputePollInterval(connBase, isLowPower: false));
        Assert.Equal(TimeSpan.FromSeconds(5.0), tracker.ComputePollInterval(dnsBase, isLowPower: false));

        tracker.RecordFailure(new HttpRequestException("connection refused"));
        Assert.Equal(2, tracker.ConsecutiveFailures);
        Assert.Equal(TimeSpan.FromSeconds(4.0), tracker.ComputePollInterval(connBase, isLowPower: false));
        Assert.Equal(TimeSpan.FromSeconds(10.0), tracker.ComputePollInterval(dnsBase, isLowPower: false));

        tracker.RecordFailure(new HttpRequestException("bad gateway", null, HttpStatusCode.BadGateway));
        Assert.Equal(3, tracker.ConsecutiveFailures);
        Assert.Equal(TimeSpan.FromSeconds(8.0), tracker.ComputePollInterval(connBase, isLowPower: false));
        Assert.Equal(TimeSpan.FromSeconds(15.0), tracker.ComputePollInterval(dnsBase, isLowPower: false));

        tracker.RecordFailure(new TimeoutException("still timing out"));
        Assert.Equal(4, tracker.ConsecutiveFailures);
        Assert.Equal(TimeSpan.FromSeconds(15.0), tracker.ComputePollInterval(connBase, isLowPower: false));
        Assert.Equal(TimeSpan.FromSeconds(15.0), tracker.ComputePollInterval(connBase, isLowPower: true));

        // First successful response resets failure counter and restores base interval
        var okAt = new DateTimeOffset(2026, 12, 27, 10, 15, 30, TimeSpan.Zero);
        tracker.RecordSuccess(okAt);
        Assert.False(tracker.HasFailure);
        Assert.Equal(0, tracker.ConsecutiveFailures);
        Assert.Null(tracker.LastErrorMessage);
        Assert.Equal(okAt, tracker.LastSuccessUtc);
        Assert.Equal(TimeSpan.FromSeconds(1.0), tracker.ComputePollInterval(connBase, isLowPower: false));
        Assert.Equal(TimeSpan.FromSeconds(2.5), tracker.ComputePollInterval(dnsBase, isLowPower: false));
    }

    [Fact]
    public void LivePollingStateTracker_FormatsLocalizedBannerAndSanitizesMessages()
    {
        var tracker = new LivePollingStateTracker();
        var utc = TimeZoneInfo.Utc;

        // Initial load failure (no cached snapshot)
        tracker.RecordFailure(new TimeoutException("Controller API GET /dns/records timed out after 6000ms."));
        var enEmpty = tracker.FormatBanner(en: true, hasCachedData: false, timeZone: utc);
        var zhEmpty = tracker.FormatBanner(en: false, hasCachedData: false, timeZone: utc);
        Assert.Equal("Retry", enEmpty.RetryLabel);
        Assert.Equal("重试", zhEmpty.RetryLabel);
        Assert.Contains("timed out", enEmpty.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("超时", zhEmpty.Message, StringComparison.Ordinal);

        // Stale-data failure after prior successful snapshot
        var okAt = new DateTimeOffset(2026, 12, 27, 14, 23, 5, TimeSpan.Zero);
        tracker.RecordSuccess(okAt);
        tracker.RecordFailure(new HttpRequestException("unavailable", null, HttpStatusCode.ServiceUnavailable));
        var enStale = tracker.FormatBanner(en: true, hasCachedData: true, timeZone: utc);
        var zhStale = tracker.FormatBanner(en: false, hasCachedData: true, timeZone: utc);
        Assert.Contains("503", enStale.Message, StringComparison.Ordinal);
        Assert.Contains("14:23:05", enStale.Message, StringComparison.Ordinal);
        Assert.Contains("503", zhStale.Message, StringComparison.Ordinal);
        Assert.Contains("14:23:05", zhStale.Message, StringComparison.Ordinal);

        // Generic multiline exception strips stack trace / extra lines
        tracker.RecordFailure(new InvalidOperationException("Unexpected payload\n   at Dart.Core.Runtime.ClashApiClient.SendJsonAsync()"));
        var detail = tracker.FormatErrorDetail(en: true);
        Assert.Equal("Unexpected payload", detail);
        Assert.DoesNotContain("\n", detail, StringComparison.Ordinal);

        // ClearFailure resets failure state while preserving LastSuccessUtc unless requested
        tracker.ClearFailure(clearLastSuccess: false);
        Assert.False(tracker.HasFailure);
        Assert.Equal(0, tracker.ConsecutiveFailures);
        Assert.Equal(okAt, tracker.LastSuccessUtc);

        tracker.ClearFailure(clearLastSuccess: true);
        Assert.Null(tracker.LastSuccessUtc);
    }

    [Fact]
    public async Task StartupIssue_InitializeOnStartup_RecordsSkippedTunAutoResumeAndClearsOnDismiss()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-startup-tun-{Guid.NewGuid():N}");
        var fakeBinDir = Path.Combine(tempRoot, "bin");
        Directory.CreateDirectory(Path.Combine(fakeBinDir, "fletch"));
        File.WriteAllText(Path.Combine(fakeBinDir, "fletch", AppConstants.FletchBinaryName), "stub");
        try
        {
            using var ctrl = new DartController(tempRoot, bundledBinDirectory: fakeBinDir);
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = true; });
            ctrl.Store.LastRunning = true;
            ctrl.CanAutoResumeTunForTest = () => false;

            var toasts = new List<(string Msg, bool IsError)>();
            ctrl.ToastRequested += (m, e) => toasts.Add((m, e));

            await ctrl.InitializeOnStartupAsync();

            Assert.Equal(StartupIssueKind.TunAutoResumeSkipped, ctrl.StartupIssueKind);
            Assert.Equal(CoreRuntimeState.Stopped, ctrl.RuntimeState);
            var st = await ctrl.GetRuntimeStatusAsync();
            Assert.False(st.Running);
            Assert.Equal("stopped", st.RuntimeState);
            Assert.Equal("tun-auto-resume-skipped", st.StartupIssueState);
            Assert.False(string.IsNullOrWhiteSpace(st.StartupIssueMessage));
            Assert.Contains("Start Core", st.StartupIssueMessage!, StringComparison.OrdinalIgnoreCase);

            var toast = Assert.Single(toasts);
            Assert.False(toast.IsError);
            Assert.Equal(st.StartupIssueMessage, toast.Msg);

            // Dismissing clears the startup issue and restores "none"
            ctrl.ClearStartupIssue();
            Assert.Equal(StartupIssueKind.None, ctrl.StartupIssueKind);
            var stCleared = await ctrl.GetRuntimeStatusAsync();
            Assert.Equal("none", stCleared.StartupIssueState);
            Assert.Null(stCleared.StartupIssueMessage);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StartupIssue_InitializeOnStartup_RecordsCoreStartFailureAndClearsOnSuccessfulStart()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-startup-fail-{Guid.NewGuid():N}");
        var fakeBinDir = Path.Combine(tempRoot, "bin");
        Directory.CreateDirectory(Path.Combine(fakeBinDir, "fletch"));
        File.WriteAllText(Path.Combine(fakeBinDir, "fletch", AppConstants.FletchBinaryName), "stub");
        try
        {
            using var ctrl = new DartController(tempRoot, bundledBinDirectory: fakeBinDir);
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
            const string yaml = """
                proxies:
                  - name: Startup-Node
                    type: socks5
                    server: 127.0.0.1
                    port: 1081
                rules:
                  - MATCH,DIRECT
                """;
            await ctrl.AddSubscriptionAsync("StartupSub", yaml);
            ctrl.Store.LastRunning = true;

            var toasts = new List<(string Msg, bool IsError)>();
            ctrl.ToastRequested += (m, e) => toasts.Add((m, e));
            ctrl.Runtime.StartCoreTestHook = (_, _) => throw new InvalidOperationException("Simulated core launch failure");

            await ctrl.InitializeOnStartupAsync();

            Assert.Equal(StartupIssueKind.CoreStartFailed, ctrl.StartupIssueKind);
            Assert.Equal(CoreRuntimeState.Stopped, ctrl.RuntimeState);
            var stFailed = await ctrl.GetRuntimeStatusAsync();
            Assert.False(stFailed.Running);
            Assert.Equal("stopped", stFailed.RuntimeState);
            Assert.Equal("core-start-failed", stFailed.StartupIssueState);
            Assert.Contains("Simulated core launch failure", stFailed.StartupIssueMessage!, StringComparison.Ordinal);

            var toast = Assert.Single(toasts);
            Assert.True(toast.IsError);
            Assert.Contains("Simulated core launch failure", toast.Msg, StringComparison.Ordinal);

            // Successful core start clears the startup issue automatically
            ctrl.Runtime.StartCoreTestHook = (_, _) =>
            {
                ctrl.AttachMockRunningCoreForTest(apiPort: 29199, initTopology: true);
                return Task.CompletedTask;
            };
            await ctrl.StartCoreAsync();

            Assert.Equal(StartupIssueKind.None, ctrl.StartupIssueKind);
            var stRunning = ctrl.CaptureRuntimeStatusSnapshotSync();
            Assert.Equal("none", stRunning.StartupIssueState);
            Assert.Null(stRunning.StartupIssueMessage);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void StartupIssue_InitializationFailure_ProjectsLocalizedMessageAndClears()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-startup-init-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var ctrl = new DartController(tempRoot, bundledBinDirectory: Path.Combine(tempRoot, "empty-bin"));
            ctrl.Store.UpdateSettings(s => s.Language = "zh");

            var toasts = new List<(string Msg, bool IsError)>();
            ctrl.ToastRequested += (m, e) => toasts.Add((m, e));

            ctrl.RecordStartupIssue(StartupIssueKind.InitializationFailed, "disk read error");

            Assert.Equal(StartupIssueKind.InitializationFailed, ctrl.StartupIssueKind);
            var stZh = ctrl.CaptureRuntimeStatusSnapshotSync();
            Assert.Equal("initialization-failed", stZh.StartupIssueState);
            Assert.Contains("启动初始化失败", stZh.StartupIssueMessage!, StringComparison.Ordinal);
            Assert.Contains("disk read error", stZh.StartupIssueMessage!, StringComparison.Ordinal);

            var toast = Assert.Single(toasts);
            Assert.True(toast.IsError);
            Assert.Equal(stZh.StartupIssueMessage, toast.Msg);

            // Switching language updates projected message dynamically
            ctrl.Store.UpdateSettings(s => s.Language = "en");
            var stEn = ctrl.CaptureRuntimeStatusSnapshotSync();
            Assert.Contains("Startup initialization failed", stEn.StartupIssueMessage!, StringComparison.Ordinal);

            ctrl.ClearStartupIssue();
            var stCleared = ctrl.CaptureRuntimeStatusSnapshotSync();
            Assert.Equal("none", stCleared.StartupIssueState);
            Assert.Null(stCleared.StartupIssueMessage);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TrayMenuFormatting_ProxyEnvCommands_FormatPowerShellCmdAndBashWithPortValidation()
    {
        Assert.Equal(
            "$env:HTTP_PROXY=\"http://127.0.0.1:7890\"; $env:HTTPS_PROXY=\"http://127.0.0.1:7890\"; $env:ALL_PROXY=\"socks5://127.0.0.1:7890\"",
            Dart.Core.SystemIntegration.TrayMenuFormatting.FormatProxyEnvCommand(
                Dart.Core.SystemIntegration.ProxyEnvShell.PowerShell, 7890));
        Assert.Equal(
            "set HTTP_PROXY=http://127.0.0.1:10808 && set HTTPS_PROXY=http://127.0.0.1:10808 && set ALL_PROXY=socks5://127.0.0.1:10808",
            Dart.Core.SystemIntegration.TrayMenuFormatting.FormatProxyEnvCommand(
                Dart.Core.SystemIntegration.ProxyEnvShell.Cmd, 10808));
        Assert.Equal(
            "export http_proxy=http://127.0.0.1:9090 https_proxy=http://127.0.0.1:9090 all_proxy=socks5://127.0.0.1:9090",
            Dart.Core.SystemIntegration.TrayMenuFormatting.FormatProxyEnvCommand(
                Dart.Core.SystemIntegration.ProxyEnvShell.Bash, 9090));

        // Invalid ports fall back to DefaultMixedPort (7890)
        Assert.Contains("127.0.0.1:7890", Dart.Core.SystemIntegration.TrayMenuFormatting.FormatProxyEnvCommand(
            Dart.Core.SystemIntegration.ProxyEnvShell.PowerShell, 0));
        Assert.Contains("127.0.0.1:7890", Dart.Core.SystemIntegration.TrayMenuFormatting.FormatProxyEnvCommand(
            Dart.Core.SystemIntegration.ProxyEnvShell.Bash, 70000));
    }

    [Fact]
    public void TrayMenuFormatting_EscapeAndLabels_EscapesWin32MnemonicsAndFormatsDelay()
    {
        Assert.Equal("", Dart.Core.SystemIntegration.TrayMenuFormatting.EscapeMenuText(null));
        Assert.Equal("", Dart.Core.SystemIntegration.TrayMenuFormatting.EscapeMenuText(""));
        Assert.Equal("AT&&T && Co.", Dart.Core.SystemIntegration.TrayMenuFormatting.EscapeMenuText("AT&T & Co."));
        Assert.Equal("HK&&SG-01 (42 ms)", Dart.Core.SystemIntegration.TrayMenuFormatting.FormatNodeMenuLabel("HK&SG-01", 42));
        Assert.Equal("HK&&SG-01", Dart.Core.SystemIntegration.TrayMenuFormatting.FormatNodeMenuLabel("HK&SG-01", null));
        Assert.Equal("HK&&SG-01", Dart.Core.SystemIntegration.TrayMenuFormatting.FormatNodeMenuLabel("HK&SG-01", 0));
        Assert.Equal("More Nodes... (+12)", Dart.Core.SystemIntegration.TrayMenuFormatting.FormatMoreNodesLabel("More Nodes...", 12));
        Assert.Equal("More Nodes...", Dart.Core.SystemIntegration.TrayMenuFormatting.FormatMoreNodesLabel("More Nodes...", 0));
    }

    [Fact]
    public void TrayMenuFormatting_PlanCappedItems_CapsLongListsAndRetainsSelectedItem()
    {
        var nodes = Enumerable.Range(1, 30).Select(i => $"Node-{i:00}").ToList();

        // Under cap
        var small = Dart.Core.SystemIntegration.TrayMenuFormatting.PlanCappedItems(nodes.Take(5).ToList(), maxItems: 10);
        Assert.Equal(5, small.Visible.Count);
        Assert.Equal(0, small.OverflowCount);

        // Over cap without selection
        var capped = Dart.Core.SystemIntegration.TrayMenuFormatting.PlanCappedItems(nodes, maxItems: 10);
        Assert.Equal(10, capped.Visible.Count);
        Assert.Equal(20, capped.OverflowCount);
        Assert.Equal("Node-01", capped.Visible[0]);
        Assert.Equal("Node-10", capped.Visible[^1]);

        // Over cap with selected item beyond cap -> selected item is kept visible
        var withSelected = Dart.Core.SystemIntegration.TrayMenuFormatting.PlanCappedItems(
            nodes, maxItems: 10, isSelected: static n => n == "Node-27");
        Assert.Equal(10, withSelected.Visible.Count);
        Assert.Equal(20, withSelected.OverflowCount);
        Assert.Contains("Node-27", withSelected.Visible);
        Assert.Equal("Node-09", withSelected.Visible[8]);
        Assert.Equal("Node-27", withSelected.Visible[9]);

        // Zero cap returns empty with full overflow
        var zero = Dart.Core.SystemIntegration.TrayMenuFormatting.PlanCappedItems(nodes, maxItems: 0);
        Assert.Empty(zero.Visible);
        Assert.Equal(30, zero.OverflowCount);
    }

    [Fact]
    public void I18n_NewTrayKeys_HaveExpectedChineseAndEnglishTranslations()
    {
        string[] trayKeys =
        [
            "tray.tunMode",
            "tray.profiles",
            "tray.localNodes",
            "tray.noProfile",
            "tray.outbound",
            "tray.moreNodes",
            "tray.copyProxyEnv",
            "tray.copiedPowerShell",
            "tray.copiedCmd",
            "tray.copiedBash"
        ];

        foreach (var key in trayKeys)
        {
            var zh = I18n.T(key, "zh");
            var en = I18n.T(key, "en");
            Assert.False(string.IsNullOrWhiteSpace(zh), $"Missing zh translation for '{key}'");
            Assert.False(string.IsNullOrWhiteSpace(en), $"Missing en translation for '{key}'");
            Assert.NotEqual(key, zh);
            Assert.NotEqual(key, en);
            Assert.NotEqual(zh, en);
        }
    }

    [Fact]
    public async Task LogWindowPlanner_FormatEntriesForExport_RedactsSensitiveTokensAndHandlesEmpty()
    {
        Assert.Equal(string.Empty, LogWindowPlanner.FormatEntriesForExport([]));

        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-log-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var ctrl = new DartController(tempRoot, bundledBinDirectory: Path.Combine(tempRoot, "empty-bin"));
            const string yaml = """
                proxies:
                  - name: Secret-Node
                    type: ss
                    server: secret-host.example.com
                    port: 8388
                    cipher: aes-256-gcm
                    password: super-secret-password-999
                rules:
                  - MATCH,DIRECT
                """;
            await ctrl.AddSubscriptionAsync("ExportRedactionSub", yaml);

            var ts = new DateTimeOffset(2026, 6, 15, 9, 30, 45, TimeSpan.Zero);
            var entries = new List<LogEntry>
            {
                new() { Sequence = 1, Timestamp = ts, Level = "info", Line = $"connecting with password=super-secret-password-999 api={ctrl.Core.ClashApiSecret}" },
                new() { Sequence = 2, Timestamp = ts.AddSeconds(5), Level = "error", Line = "dial failed on secret-host.example.com" }
            };

            var exported = LogWindowPlanner.FormatEntriesForExport(entries, ctrl.Toolbox.RedactForExport);
            var lines = exported.Split(["\r\n", "\n"], StringSplitOptions.None);
            Assert.Equal(2, lines.Length);
            Assert.StartsWith("[2026-06-15 09:30:45] [INFO] ", lines[0], StringComparison.Ordinal);
            Assert.StartsWith("[2026-06-15 09:30:50] [ERROR] ", lines[1], StringComparison.Ordinal);
            Assert.DoesNotContain("super-secret-password-999", exported, StringComparison.Ordinal);
            Assert.DoesNotContain(ctrl.Core.ClashApiSecret, exported, StringComparison.Ordinal);
            Assert.Contains("<redacted>", exported, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AppStore_CustomNodeMutationsAndSnapshotRestore_AdvanceVersionCounters()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-custom-ver-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var store = new AppStore(tempRoot);
            var v0 = store.CustomNodesVersion;
            var e0 = store.StoreEpoch;

            // 1. SaveCustomNode (insert) advances CustomNodesVersion without changing StoreEpoch
            var saved = store.SaveCustomNode(new CustomNodeRecord
            {
                Id = "cn-ver-1",
                Enabled = true,
                Node = new ProxyNode
                {
                    Name = "VerNode-1",
                    Type = "ss",
                    Server = "1.2.3.4",
                    Port = 8388,
                    Cipher = "aes-256-gcm",
                    Password = "pw-1"
                }
            });
            var v1 = store.CustomNodesVersion;
            Assert.True(v1 > v0, $"Expected SaveCustomNode insert to advance CustomNodesVersion ({v0} -> {v1})");
            Assert.Equal(e0, store.StoreEpoch);

            // 2. SaveCustomNode (in-place update) advances CustomNodesVersion
            saved.Enabled = false;
            store.SaveCustomNode(saved);
            var v2 = store.CustomNodesVersion;
            Assert.True(v2 > v1, $"Expected SaveCustomNode update to advance CustomNodesVersion ({v1} -> {v2})");
            Assert.Equal(e0, store.StoreEpoch);

            // 3. SaveCustomNodesBatch advances CustomNodesVersion
            var batch = store.SaveCustomNodesBatch(
            [
                new ProxyNode
                {
                    Name = "BatchNode-1",
                    Type = "ss",
                    Server = "5.6.7.8",
                    Port = 8388,
                    Cipher = "aes-256-gcm",
                    Password = "pw-2"
                },
                new ProxyNode
                {
                    Name = "BatchNode-2",
                    Type = "trojan",
                    Server = "9.9.9.9",
                    Port = 443,
                    Password = "pw-3"
                }
            ]);
            Assert.Equal(2, batch.Count);
            var v3 = store.CustomNodesVersion;
            Assert.True(v3 > v2, $"Expected SaveCustomNodesBatch to advance CustomNodesVersion ({v2} -> {v3})");
            Assert.Equal(e0, store.StoreEpoch);

            // Export snapshot before removal so restore brings back prior state
            var snapshot = store.ExportSnapshot();

            // 4. RemoveCustomNode on non-existent ID does not advance CustomNodesVersion
            Assert.False(store.RemoveCustomNode("cn-does-not-exist"));
            Assert.Equal(v3, store.CustomNodesVersion);

            // 5. RemoveCustomNode on existing ID advances CustomNodesVersion
            Assert.True(store.RemoveCustomNode(saved.Id));
            var v4 = store.CustomNodesVersion;
            Assert.True(v4 > v3, $"Expected RemoveCustomNode to advance CustomNodesVersion ({v3} -> {v4})");
            Assert.Equal(e0, store.StoreEpoch);

            // 6. Backup snapshot restore advances both CustomNodesVersion and StoreEpoch
            store.ReplaceSnapshot(snapshot);
            var v5 = store.CustomNodesVersion;
            var e1 = store.StoreEpoch;
            Assert.True(v5 > v4, $"Expected ReplaceSnapshot to advance CustomNodesVersion ({v4} -> {v5})");
            Assert.True(e1 > e0, $"Expected ReplaceSnapshot to advance StoreEpoch ({e0} -> {e1})");
            Assert.Equal(3, store.ListCustomNodes().Count);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BackgroundNotificationRouter_FallsBackToTrayBalloonTruncatesAndFormatsWarningTooltip()
    {
        var winRtCalls = 0;
        var balloonCalls = new List<(string Title, string Message, bool IsError, string Tab)>();

        // 1. Respects Notifications = false
        var suppressed = BackgroundNotificationRouter.TryDeliver(
            notificationsEnabled: false,
            title: "Dart Network Alert",
            message: "Startup failed",
            isError: true,
            targetTab: "logs",
            tryWinRt: (_, _, _) => { winRtCalls++; return true; },
            tryTrayBalloon: (t, m, err, tab) => { balloonCalls.Add((t, m, err, tab)); return true; });
        Assert.False(suppressed);
        Assert.Equal(0, winRtCalls);
        Assert.Empty(balloonCalls);

        // 2. When WinRT is unregistered (returns false), falls back to tray balloon and truncates to 63 / 255 chars
        var longTitle = new string('T', 90);
        var longMessage = new string('M', 310);
        var deliveredFallback = BackgroundNotificationRouter.TryDeliver(
            notificationsEnabled: true,
            title: longTitle,
            message: longMessage,
            isError: true,
            targetTab: "logs",
            tryWinRt: (_, _, _) => { winRtCalls++; return false; },
            tryTrayBalloon: (t, m, err, tab) => { balloonCalls.Add((t, m, err, tab)); return true; });
        Assert.True(deliveredFallback);
        Assert.Equal(1, winRtCalls);
        var b = Assert.Single(balloonCalls);
        Assert.Equal(BackgroundNotificationRouter.MaxWin32BalloonTitleLength, b.Title.Length);
        Assert.Equal(BackgroundNotificationRouter.MaxWin32BalloonMessageLength, b.Message.Length);
        Assert.EndsWith("…", b.Title, StringComparison.Ordinal);
        Assert.EndsWith("…", b.Message, StringComparison.Ordinal);
        Assert.True(b.IsError);
        Assert.Equal("logs", b.Tab);

        // 3. When WinRT succeeds, does NOT invoke tray balloon fallback
        balloonCalls.Clear();
        var deliveredWinRt = BackgroundNotificationRouter.TryDeliver(
            notificationsEnabled: true,
            title: "Dart",
            message: "TUN skipped",
            isError: false,
            targetTab: "dashboard",
            tryWinRt: (_, _, _) => { winRtCalls++; return true; },
            tryTrayBalloon: (t, m, err, tab) => { balloonCalls.Add((t, m, err, tab)); return true; });
        Assert.True(deliveredWinRt);
        Assert.Equal(2, winRtCalls);
        Assert.Empty(balloonCalls);

        // 4. Tray stopped tooltip reflects localized startup issues and resets when cleared
        Assert.Equal(AppConstants.AppName, BackgroundNotificationRouter.FormatTrayStoppedTooltip(StartupIssueKind.None, "en"));
        var tunTipEn = BackgroundNotificationRouter.FormatTrayStoppedTooltip(StartupIssueKind.TunAutoResumeSkipped, "en");
        Assert.Contains("TUN auto-resume requires authorization", tunTipEn, StringComparison.Ordinal);
        Assert.True(tunTipEn.Length <= BackgroundNotificationRouter.MaxWin32TooltipLength);

        var coreTipZh = BackgroundNotificationRouter.FormatTrayStoppedTooltip(StartupIssueKind.CoreStartFailed, "zh");
        Assert.Contains("内核自动启动失败", coreTipZh, StringComparison.Ordinal);
        Assert.True(coreTipZh.Length <= BackgroundNotificationRouter.MaxWin32TooltipLength);

        var initTipEn = BackgroundNotificationRouter.FormatTrayStoppedTooltip(StartupIssueKind.InitializationFailed, "en");
        Assert.Contains("Startup initialization failed", initTipEn, StringComparison.Ordinal);
    }

    [Fact]
    public void DartController_RaiseToast_ErrorPersistsToGuiLogWithErrorLevel_AndSuccessDoesNot()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-toast-log-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var ctrl = new DartController(tempRoot);
            ctrl.Core.ClearLogs();

            var received = new List<(string Message, bool IsError)>();
            ctrl.ToastRequested += (msg, err) => received.Add((msg, err));

            ctrl.RaiseToast("Saved successfully.", isError: false);
            Assert.Empty(ctrl.Core.GetRecentLogs());

            ctrl.RaiseToast("   ", isError: true);
            Assert.Empty(ctrl.Core.GetRecentLogs());

            ctrl.RaiseToast("端口 7890 已被占用", isError: true);
            ctrl.RaiseToast("Failed to start Fletch core: port 7890 is already in use.", isError: true);
            ctrl.RaiseToast("level=error already tagged error", isError: true);

            var logs = ctrl.Core.GetRecentLogs();
            Assert.Equal(3, logs.Count);
            Assert.All(logs, entry => Assert.Equal("error", entry.Level));
            Assert.Contains("端口 7890 已被占用", logs[0].Line, StringComparison.Ordinal);
            Assert.Contains("Failed to start Fletch core: port 7890 is already in use.", logs[1].Line, StringComparison.Ordinal);
            Assert.Equal("[gui] level=error already tagged error", logs[2].Line);

            Assert.Equal(5, received.Count);
            Assert.False(received[0].IsError);
            Assert.True(received[2].IsError);
            Assert.Equal("端口 7890 已被占用", received[2].Message);

            Assert.Equal("level=error plain failure", DartController.FormatGuiErrorMessage("plain failure"));
            Assert.Equal("level=error existing marker", DartController.FormatGuiErrorMessage("level=error existing marker"));
            Assert.Equal("level=fatal crash marker", DartController.FormatGuiErrorMessage("level=fatal crash marker"));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LiveRuleLoader_ShouldLoadAuthoritativeLiveRules_OnlyForLiveSubTab()
    {
        Assert.True(LiveRuleLoader.ShouldLoadAuthoritativeLiveRules("live"));
        Assert.False(LiveRuleLoader.ShouldLoadAuthoritativeLiveRules("local"));
        Assert.False(LiveRuleLoader.ShouldLoadAuthoritativeLiveRules("remote"));
        Assert.False(LiveRuleLoader.ShouldLoadAuthoritativeLiveRules(""));
        Assert.False(LiveRuleLoader.ShouldLoadAuthoritativeLiveRules(null));
    }

    [Fact]
    public void LiveRuleLoader_LoadAuthoritativeAsync_RunningCore_LoadsAndParsesOffCallerThread()
    {
        var callerThreadId = -1;
        var apiThreadId = -1;
        var apiCalls = 0;
        var fallbackCalls = 0;

        (List<RuleDisplayItem> Items, bool IsLive) result = default;
        Exception? failure = null;

        var uiThread = new Thread(() =>
        {
            try
            {
                callerThreadId = Environment.CurrentManagedThreadId;
                result = LiveRuleLoader.LoadAuthoritativeAsync(
                    isCoreRunning: true,
                    getLiveRulesAsync: ct =>
                    {
                        Interlocked.Increment(ref apiCalls);
                        Volatile.Write(ref apiThreadId, Environment.CurrentManagedThreadId);
                        return Task.FromResult(new List<ClashRuleItem>
                        {
                            new() { Type = "domain-suffix", Payload = "example.com", Proxy = "DIRECT" },
                            new() { Type = "match", Payload = "", Proxy = "REJECT" },
                            new() { Type = "ip-cidr", Payload = "10.0.0.0/8", Proxy = "🚀 Proxy" }
                        });
                    },
                    buildCurrentConfigAsync: () =>
                    {
                        Interlocked.Increment(ref fallbackCalls);
                        throw new InvalidOperationException("Fallback should not run when live rules succeed.");
                    }).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        { IsBackground = true };

        uiThread.Start();
        uiThread.Join();

        Assert.Null(failure);
        Assert.True(result.IsLive);
        Assert.Equal(1, apiCalls);
        Assert.Equal(0, fallbackCalls);
        Assert.NotEqual(callerThreadId, apiThreadId);
        Assert.Equal(3, result.Items.Count);
        Assert.Equal("DOMAIN-SUFFIX", result.Items[0].TypeUpper);
        Assert.Equal((byte)1, result.Items[0].CategoryId);
        Assert.Equal((byte)2, result.Items[1].CategoryId);
        Assert.Equal((byte)0, result.Items[2].CategoryId);
    }

    [Fact]
    public void LiveRuleLoader_LoadAuthoritativeAsync_StoppedCore_RunsFallbackConfigBuildOffUiThread()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-live-rule-bg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var ctrl = new DartController(tempDir);
            var subRules = Enumerable.Range(0, 200)
                .Select(i => $"DOMAIN-SUFFIX,rule-{i:D3}.example.com,🚀 Proxy")
                .ToList();
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-bg",
                Name = "Stopped Core Fallback Sub",
                Format = "clash",
                Nodes =
                [
                    new ProxyNode { Name = "Node-1", Type = "ss", Server = "1.2.3.4", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }
                ],
                ClashRules = subRules
            }, makeActiveIfNone: true);

            var callerThreadId = -1;
            var fallbackThreadId = -1;
            var fallbackWasThreadPool = false;
            var apiCalls = 0;
            var fallbackCalls = 0;
            (List<RuleDisplayItem> Items, bool IsLive) result = default;
            Exception? failure = null;

            var uiThread = new Thread(() =>
            {
                try
                {
                    callerThreadId = Environment.CurrentManagedThreadId;
                    result = LiveRuleLoader.LoadAuthoritativeAsync(
                        isCoreRunning: false,
                        getLiveRulesAsync: _ =>
                        {
                            Interlocked.Increment(ref apiCalls);
                            return Task.FromResult(new List<ClashRuleItem>());
                        },
                        buildCurrentConfigAsync: () =>
                        {
                            Interlocked.Increment(ref fallbackCalls);
                            Volatile.Write(ref fallbackThreadId, Environment.CurrentManagedThreadId);
                            Volatile.Write(ref fallbackWasThreadPool, Thread.CurrentThread.IsThreadPoolThread);
                            return ctrl.BuildCurrentConfigInternalAsync();
                        }).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            })
            { IsBackground = true };

            uiThread.Start();
            uiThread.Join();

            Assert.Null(failure);
            Assert.False(result.IsLive);
            Assert.Equal(0, apiCalls);
            Assert.Equal(1, fallbackCalls);
            Assert.NotEqual(callerThreadId, fallbackThreadId);
            Assert.True(fallbackWasThreadPool, "Expected fallback BuildCurrentConfigInternalAsync to execute on a thread-pool thread.");
            Assert.True(result.Items.Count >= subRules.Count, $"Expected at least {subRules.Count} parsed rules, got {result.Items.Count}.");
            Assert.Contains(result.Items, r => r.Payload == "rule-000.example.com" && r.TypeUpper == "DOMAIN-SUFFIX");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LiveRuleLoader_LoadAuthoritativeAsync_Cancellation_AbortsWithoutFallback()
    {
        using var cts = new CancellationTokenSource();
        var apiStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fallbackCalls = 0;

        var loadTask = LiveRuleLoader.LoadAuthoritativeAsync(
            isCoreRunning: true,
            getLiveRulesAsync: async ct =>
            {
                apiStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return [];
            },
            buildCurrentConfigAsync: () =>
            {
                Interlocked.Increment(ref fallbackCalls);
                throw new InvalidOperationException("Fallback must not run when canceled.");
            },
            cts.Token);

        await apiStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loadTask);
        Assert.Equal(0, fallbackCalls);
    }

    [Fact]
    public void RulesView_RefreshAsync_DoesNotEagerlyLoadLiveRulesOnNonLiveSubTabs_Regression()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Dart.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var rulesViewPath = Path.Combine(dir!.FullName, "src", "Dart.App", "Views", "RulesView.cs");
        var source = File.ReadAllText(rulesViewPath);

        var refreshStart = source.IndexOf("private async Task RefreshAsync(", StringComparison.Ordinal);
        Assert.True(refreshStart >= 0, "Could not locate RefreshAsync in RulesView.cs.");
        var refreshEnd = source.IndexOf("private void CacheSubRuleCount(", refreshStart, StringComparison.Ordinal);
        Assert.True(refreshEnd > refreshStart, "Could not locate end of RefreshAsync in RulesView.cs.");
        var refreshBody = source[refreshStart..refreshEnd];

        var firstLoad = refreshBody.IndexOf("LoadAuthoritativeLiveRulesAsync(", StringComparison.Ordinal);
        Assert.True(firstLoad >= 0, "Expected RefreshAsync to load authoritative live rules for the live sub-tab.");
        var secondLoad = refreshBody.IndexOf("LoadAuthoritativeLiveRulesAsync(", firstLoad + 1, StringComparison.Ordinal);
        Assert.Equal(-1, secondLoad);

        var renderStoreIdx = refreshBody.IndexOf("RenderStoreRulesSync(", StringComparison.Ordinal);
        Assert.True(renderStoreIdx > firstLoad, "Expected non-live RenderStoreRulesSync path to occur after the live sub-tab early return.");
        Assert.DoesNotContain("LoadAuthoritativeLiveRulesAsync(", refreshBody[renderStoreIdx..], StringComparison.Ordinal);
        Assert.Contains("LiveRuleLoader.ShouldLoadAuthoritativeLiveRules(_activeSubTab)", refreshBody, StringComparison.Ordinal);
        Assert.Contains("_liveWork.Cancel()", refreshBody, StringComparison.Ordinal);
    }

    [Fact]
    public void CountVectorOps_ApplyTailDelta_EmitsIncrementalTailNotificationsAndCachesBoxedIndices()
    {
        var count = 10;
        var events = new List<(string Action, int Index, int CountAtEvent)>();

        // Stable count emits nothing
        Assert.False(CountVectorOps.ApplyTailDelta(ref count, 10, i => events.Add(("add", i, count)), i => events.Add(("remove", i, count))));
        Assert.Empty(events);

        // Grow 10 -> 13 emits tail Adds at 10, 11, 12
        Assert.True(CountVectorOps.ApplyTailDelta(ref count, 13, i => events.Add(("add", i, count)), i => events.Add(("remove", i, count))));
        Assert.Equal(13, count);
        Assert.Equal(3, events.Count);
        Assert.Equal(("add", 10, 11), events[0]);
        Assert.Equal(("add", 11, 12), events[1]);
        Assert.Equal(("add", 12, 13), events[2]);

        // Shrink 13 -> 9 emits tail Removes at 12, 11, 10, 9
        events.Clear();
        Assert.True(CountVectorOps.ApplyTailDelta(ref count, 9, i => events.Add(("add", i, count)), i => events.Add(("remove", i, count))));
        Assert.Equal(9, count);
        Assert.Equal(4, events.Count);
        Assert.Equal(("remove", 12, 12), events[0]);
        Assert.Equal(("remove", 11, 11), events[1]);
        Assert.Equal(("remove", 10, 10), events[2]);
        Assert.Equal(("remove", 9, 9), events[3]);

        // Cached index boxing
        Assert.Equal(0, CountVectorOps.BoxIndex(0));
        Assert.Equal(8, CountVectorOps.BoxIndex(8));
        Assert.Same(CountVectorOps.BoxIndex(5), CountVectorOps.BoxIndex(5));
    }

    [Fact]
    public void RealizedElementTracker_TracksLifecycleAndBindsOnlyRealizedInRange()
    {
        var tracker = new RealizedElementTracker<object>();
        var rows = Enumerable.Range(0, 15).Select(_ => new object()).ToArray();
        for (var i = 0; i < rows.Length; i++)
            tracker.OnPrepared(rows[i], i + 20);

        Assert.Equal(15, tracker.RealizedCount);

        // Move index of row[0] and clear row[1] and row[2]
        tracker.OnIndexChanged(rows[0], 5);
        tracker.OnClearing(rows[1]);
        tracker.OnClearing(rows[2]);
        Assert.Equal(13, tracker.RealizedCount);

        var bound = new List<(object El, int Index)>();
        var countBound = tracker.BindRealizedInRange(300, (el, idx) => bound.Add((el, idx)));
        Assert.Equal(13, countBound);
        Assert.Equal(13, bound.Count);
        Assert.Contains((rows[0], 5), bound);
        Assert.DoesNotContain(bound, b => ReferenceEquals(b.El, rows[1]) || ReferenceEquals(b.El, rows[2]));

        // Shrink count to 25: only indices < 25 should be bound
        bound.Clear();
        var shrunkBound = tracker.BindRealizedInRange(25, (el, idx) => bound.Add((el, idx)));
        Assert.Equal(bound.Count, shrunkBound);
        Assert.All(bound, b => Assert.True(b.Index < 25));
        Assert.Contains((rows[0], 5), bound);
        Assert.DoesNotContain(bound, b => b.Index >= 25);

        tracker.Clear();
        Assert.Equal(0, tracker.RealizedCount);
    }

    [Fact]
    public void ConnectionAnalytics_ProjectSnapshot_MatchesDirectFilterSortCountAndAggregate()
    {
        var nowUtc = new DateTimeOffset(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);
        var active = new List<ConnectionItem>(60);
        var closed = new List<ConnectionItem>(30);
        for (var i = 0; i < 60; i++)
        {
            active.Add(new ConnectionItem
            {
                Id = $"live-{i}",
                Start = nowUtc.AddSeconds(-(i * 3 + 5)).ToString("O"),
                Download = 10_000L * (i + 1),
                Upload = 2_000L * (i + 1),
                DownloadRate = (i % 7) * 4096L,
                UploadRate = (i % 5) * 1024L,
                Rule = i % 3 == 0 ? "DOMAIN-SUFFIX" : "IP-CIDR",
                RulePayload = $"svc{i % 10}.example.com",
                Chains = i % 4 == 0 ? ["DIRECT"] : [$"HK-0{(i % 3) + 1}", "Proxy"],
                Metadata = new ConnectionMetadata
                {
                    Network = i % 4 == 0 ? "udp" : "tcp",
                    Host = $"host{i % 15}.example.com",
                    DestinationIp = $"198.51.100.{i + 1}",
                    DestinationPort = "443",
                    ProcessPath = $@"C:\Apps\worker{i % 6}.exe"
                }
            });
        }
        for (var i = 0; i < 30; i++)
        {
            closed.Add(new ConnectionItem
            {
                Id = $"closed-{i}",
                Start = nowUtc.AddSeconds(-(i * 10 + 120)).ToString("O"),
                ClosedAtUnixMs = nowUtc.AddSeconds(-(i + 1)).ToUnixTimeMilliseconds(),
                Download = 50_000L * (i + 1),
                Upload = 5_000L * (i + 1),
                Rule = "DOMAIN-SUFFIX",
                RulePayload = $"old{i % 5}.example.com",
                Chains = ["JP-01", "Proxy"],
                Metadata = new ConnectionMetadata
                {
                    Network = i % 3 == 0 ? "udp" : "tcp",
                    Host = $"old{i % 5}.example.com",
                    DestinationIp = $"203.0.113.{i + 1}",
                    DestinationPort = "443",
                    ProcessPath = $@"C:\Apps\old{i % 3}.exe"
                }
            });
        }
        var snap = new ConnectionSnapshotView
        {
            Sequence = 42,
            TotalConnections = active.Count,
            Rows = active,
            ClosedRows = closed
        };

        // 1. Live mode with filter + sort
        var liveReq = new ConnectionProjectionRequest("live", "example", "tcp", "proxy", "", "downRate", true, "outbound", true);
        var liveProj = ConnectionAnalytics.ProjectSnapshot(snap, liveReq, nowUtc);
        var expectedLiveFiltered = active.Where(r => ConnectionAnalytics.MatchesFilters(r, "example", "tcp", "proxy", "")).ToList();
        var expectedLiveSorted = ConnectionAnalytics.SortConnections(expectedLiveFiltered, "downRate", true, nowUtc);
        Assert.Equal(expectedLiveSorted.Select(static c => c.Id), liveProj.Rows.Select(static c => c.Id));
        Assert.Equal(expectedLiveSorted.Count, liveProj.MatchedCount);
        Assert.Equal(expectedLiveSorted.Count, liveProj.TcpCount);
        Assert.Equal(0, liveProj.UdpCount);

        // 2. Closed mode maps downRate -> downTotal
        var closedReq = new ConnectionProjectionRequest("closed", "", "", "", "", "downRate", true, "outbound", true);
        var closedProj = ConnectionAnalytics.ProjectSnapshot(snap, closedReq, nowUtc);
        var expectedClosed = ConnectionAnalytics.SortConnections(closed, "downTotal", true, nowUtc);
        Assert.Equal(expectedClosed.Select(static c => c.Id), closedProj.Rows.Select(static c => c.Id));
        var expectedClosedTcp = expectedClosed.Count(static c => string.Equals(c.Metadata.Network, "tcp", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(expectedClosedTcp, closedProj.TcpCount);
        Assert.Equal(expectedClosed.Count - expectedClosedTcp, closedProj.UdpCount);

        // 3. Stats mode matches AggregateWithCounts
        var statsReq = new ConnectionProjectionRequest("stats", "example", "", "", "", "time", true, "process", true);
        var statsProj = ConnectionAnalytics.ProjectSnapshot(snap, statsReq, nowUtc);
        var (expGroups, expMatched, expTcp, expUdp) = ConnectionAnalytics.AggregateWithCounts(
            active, closed, true, "process", "example", "", "", "");
        Assert.Equal(expMatched, statsProj.MatchedCount);
        Assert.Equal(expTcp, statsProj.TcpCount);
        Assert.Equal(expUdp, statsProj.UdpCount);
        Assert.Equal(expGroups.Select(static g => (g.Key, g.ConnectionCount, g.Download, g.Upload)),
            statsProj.Groups.Select(static g => (g.Key, g.ConnectionCount, g.Download, g.Upload)));

        // 4. Filter signature parity check via record struct equality
        var modifiedReq = liveReq with { Query = "other" };
        Assert.NotEqual(liveReq, modifiedReq);
        Assert.Equal(liveReq, liveReq with { });
    }

    [Fact]
    public async Task CoreStartReadiness_ReflectsBinaryAndActiveProfileCombinations()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-readiness-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(tempRoot, "data");
        var binDir = Path.Combine(tempRoot, "bin");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(binDir);
        try
        {
            using var ctrl = new DartController(dataDir, binDir);

            // 1. Fresh install: missing Fletch binary + zero profiles/nodes
            var r0 = ctrl.GetStartReadiness(bypassBinaryCache: true);
            Assert.False(r0.CoreInstalled);
            Assert.False(r0.HasActiveProfile);
            Assert.False(r0.HasSubscriptions);
            Assert.False(r0.HasEnabledCustomNodes);
            Assert.False(r0.IsReady);

            // 2. Add a subscription while Fletch binary is still missing
            const string yaml = """
                proxies:
                  - name: ReadyNode
                    type: ss
                    server: 1.2.3.4
                    port: 8388
                    cipher: aes-256-gcm
                    password: secret
                """;
            var sub = await ctrl.AddSubscriptionAsync("ReadySub", yaml);
            var r1 = ctrl.GetStartReadiness(bypassBinaryCache: true);
            Assert.False(r1.CoreInstalled);
            Assert.True(r1.HasActiveProfile);
            Assert.True(r1.HasSubscriptions);
            Assert.False(r1.HasEnabledCustomNodes);
            Assert.False(r1.IsReady);

            // 3. Install Fletch binary -> now ready
            Directory.CreateDirectory(ctrl.Core.FletchDirectory);
            var fakeBin = Path.Combine(ctrl.Core.FletchDirectory, "fletch.exe");
            await File.WriteAllBytesAsync(fakeBin, [0x4D, 0x5A]);
            var r2 = ctrl.GetStartReadiness(bypassBinaryCache: true);
            Assert.True(r2.CoreInstalled);
            Assert.True(r2.HasActiveProfile);
            Assert.True(r2.HasSubscriptions);
            Assert.True(r2.IsReady);

            // 4. Deactivate subscription -> binary present, subscription exists, but no active profile
            await ctrl.DeactivateSubscriptionAsync();
            var r3 = ctrl.GetStartReadiness(bypassBinaryCache: true);
            Assert.True(r3.CoreInstalled);
            Assert.False(r3.HasActiveProfile);
            Assert.True(r3.HasSubscriptions);
            Assert.False(r3.HasEnabledCustomNodes);
            Assert.False(r3.IsReady);

            // 5. Add an enabled local custom node -> ready without active subscription
            await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
            {
                Id = "local-1",
                Enabled = true,
                Node = new ProxyNode
                {
                    Name = "LocalSocks",
                    Type = "socks5",
                    Server = "127.0.0.1",
                    Port = 1080
                }
            });
            var r4 = ctrl.GetStartReadiness(bypassBinaryCache: true);
            Assert.True(r4.CoreInstalled);
            Assert.True(r4.HasActiveProfile);
            Assert.True(r4.HasEnabledCustomNodes);
            Assert.True(r4.IsReady);

            Assert.NotNull(sub);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AddSubscriptionAsync_AutoStartIfReady_StartsCoreOnlyWhenRequestedAndReady()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-autostart-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(tempRoot, "data");
        var binDir = Path.Combine(tempRoot, "bin");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(binDir);
        try
        {
            var store = new AppStore(dataDir);
            var history = new ProfileHistoryStore(store.RootDirectory);
            var tx = new TransactionJournal(store.RootDirectory);
            var recovery = new RecoveryCoordinator(tx);
            using var core = new CoreManager(store, binDir);
            using var api = new ClashApiClient();
            var conns = new ConnectionSnapshotService(api);
            var sysProxy = new SystemProxyService(store);
            var ops = new OperationCoordinator();
            var tracker = new ConfigApplyTracker(ConfigApplyTracker.CaptureInitialDesiredSnapshot(store));
            var runtime = new RuntimeService(core, api, sysProxy, conns, ops, tracker, new RuntimeServiceHooks(), store);
            var activation = new ProfileActivationService(store, core, tx, recovery, runtime, tracker);

            var startCalls = 0;
            var subSvc = new SubscriptionNodeService(
                store, history, tx, recovery, runtime, tracker,
                new SubscriptionNodeServiceHooks
                {
                    StartCoreAsync = _ =>
                    {
                        Interlocked.Increment(ref startCalls);
                        return Task.CompletedTask;
                    }
                },
                core, activation);

            const string yaml = """
                proxies:
                  - name: AutoStartNode
                    type: ss
                    server: 1.2.3.4
                    port: 8388
                    cipher: aes-256-gcm
                    password: secret
                """;

            // 1. Missing binary + autoStartIfReady=true -> saves profile, does NOT start core
            await subSvc.AddSubscriptionAsync("NoCoreSub", yaml, autoStartIfReady: true);
            Assert.Equal(0, Volatile.Read(ref startCalls));

            // 2. Binary present + autoStartIfReady=false -> does NOT start core
            Directory.CreateDirectory(core.FletchDirectory);
            await File.WriteAllBytesAsync(Path.Combine(core.FletchDirectory, "fletch.exe"), [0x4D, 0x5A]);
            Assert.NotNull(core.ResolveBinaryPath(bypassCache: true));
            await subSvc.AddSubscriptionAsync("ManualSub", yaml, autoStartIfReady: false);
            Assert.Equal(0, Volatile.Read(ref startCalls));

            // 3. Binary present + autoStartIfReady=true -> starts core automatically
            await subSvc.AddSubscriptionAsync("AutoSub", yaml, autoStartIfReady: true);
            Assert.Equal(1, Volatile.Read(ref startCalls));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CoreConfigBuilder_BuildEffectiveOverrides_UsesPrecomputedInferredModesWithoutRescan()
    {
        var nodes = new[] { "HK-01", "JP-01" };
        var rawGroups = new List<PolicyGroup>
        {
            new() { Name = "Proxy", Type = "select", Members = ["HK-01", "JP-01"] },
            new() { Name = "Streaming", Type = "select", Members = ["HK-01", "JP-01"] },
            new() { Name = "DirectGroup", Type = "select", Members = ["DIRECT", "HK-01"] }
        };
        var rules = new List<string> { "DOMAIN-SUFFIX,example.com,Streaming", "MATCH,Proxy" };
        var prepared = PolicyGroupNormalizer.PrepareSourcePolicyGroups(rawGroups, nodes, []);

        var beforeFirst = PolicyGroupNormalizer.InferRuleGroupModesCallCountForTest;
        var inferred = PolicyGroupNormalizer.InferRuleGroupModes(prepared, rules, "TestSub");
        Assert.Equal(beforeFirst + 1, PolicyGroupNormalizer.InferRuleGroupModesCallCountForTest);

        var overrides = new Dictionary<string, string>(StringComparer.Ordinal) { ["Streaming"] = "direct" };
        var beforeWithPrecomputed = PolicyGroupNormalizer.InferRuleGroupModesCallCountForTest;
        var effWithPrecomputed = CoreConfigBuilder.BuildEffectiveOverrides(prepared, overrides, rules, "TestSub", inferred);
        Assert.Equal(beforeWithPrecomputed, PolicyGroupNormalizer.InferRuleGroupModesCallCountForTest);

        var beforeWithoutPrecomputed = PolicyGroupNormalizer.InferRuleGroupModesCallCountForTest;
        var effWithoutPrecomputed = CoreConfigBuilder.BuildEffectiveOverrides(prepared, overrides, rules, "TestSub");
        Assert.Equal(beforeWithoutPrecomputed + 1, PolicyGroupNormalizer.InferRuleGroupModesCallCountForTest);

        Assert.Equal(effWithoutPrecomputed, effWithPrecomputed);
        Assert.Equal("proxy", effWithPrecomputed["Proxy"]);
        Assert.Equal("direct", effWithPrecomputed["Streaming"]);
        Assert.Equal("direct", effWithPrecomputed["DirectGroup"]);
    }

    [Fact]
    public void DartController_GetCachedPolicyGroupsView_SinglePassInferenceCacheHitAndInvalidation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-pg-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var ctrl = new DartController(tempDir, tempDir);
            var sub = new HydratedSubscription
            {
                Id = "sub-pg-cache",
                Name = "CacheSub",
                Format = "clash",
                Nodes =
                [
                    new ProxyNode { Name = "HK-01", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-256-gcm", Password = "p1" },
                    new ProxyNode { Name = "JP-01", Type = "ss", Server = "2.2.2.2", Port = 8388, Cipher = "aes-256-gcm", Password = "p2" }
                ],
                PolicyGroups =
                [
                    new PolicyGroup { Name = "Streaming", Type = "select", Members = ["HK-01", "JP-01"] },
                    new PolicyGroup { Name = "AI", Type = "select", Members = ["JP-01", "HK-01"] }
                ],
                ClashRules =
                [
                    "DOMAIN-SUFFIX,netflix.com,Streaming",
                    "DOMAIN-SUFFIX,openai.com,AI",
                    "MATCH,Streaming"
                ]
            };
            ctrl.Store.SaveSubscription(sub);
            ctrl.Store.ActiveSubId = sub.Id;
            ctrl.Store.UpdateSettings(s => s.UseBuiltinRules = false);

            // 1. Cold build runs InferRuleGroupModes once (not twice)
            var inferBeforeCold = PolicyGroupNormalizer.InferRuleGroupModesCallCountForTest;
            var first = ctrl.GetCachedPolicyGroupsView();
            Assert.Equal(inferBeforeCold + 1, PolicyGroupNormalizer.InferRuleGroupModesCallCountForTest);
            Assert.Equal(2, first.Count);
            Assert.Equal("HK-01", first.Single(g => g.Name == "Streaming").CurrentOutbound);

            // 2. Repeated call with unchanged state hits cache in O(1): same list ref, 0 inferences, 0 profile clones
            var inferBeforeHit = PolicyGroupNormalizer.InferRuleGroupModesCallCountForTest;
            var clonesBeforeHit = ctrl.Store.SubscriptionCacheCloneCountForTest;
            var second = ctrl.GetCachedPolicyGroupsView();
            Assert.Same(first, second);
            Assert.Equal(inferBeforeHit, PolicyGroupNormalizer.InferRuleGroupModesCallCountForTest);
            Assert.Equal(clonesBeforeHit, ctrl.Store.SubscriptionCacheCloneCountForTest);

            // 3. Settings change (RuleGroupSelections) invalidates cache
            ctrl.Store.UpdateSettings(s => s.RuleGroupSelections["Streaming"] = "JP-01");
            var afterSelectionSetting = ctrl.GetCachedPolicyGroupsView();
            Assert.NotSame(first, afterSelectionSetting);
            Assert.Equal("JP-01", afterSelectionSetting.Single(g => g.Name == "Streaming").CurrentOutbound);

            // 4. UseBuiltinRules toggle invalidates cache
            ctrl.Store.UpdateSettings(s => s.UseBuiltinRules = true);
            Assert.Empty(ctrl.GetCachedPolicyGroupsView());
            ctrl.Store.UpdateSettings(s => s.UseBuiltinRules = false);
            var afterRestoreBuiltin = ctrl.GetCachedPolicyGroupsView();
            Assert.Equal(2, afterRestoreBuiltin.Count);

            // 5. SelectedNode change (custom node local takeover) invalidates cache
            var custom = ctrl.Store.SaveCustomNode(new CustomNodeRecord
            {
                Id = "custom-1",
                Enabled = true,
                Node = new ProxyNode { Name = "Local-01", Type = "ss", Server = "3.3.3.3", Port = 8388, Cipher = "aes-256-gcm", Password = "p3" }
            });
            Assert.NotNull(custom);
            ctrl.Store.SelectedNode = "Local-01";
            var afterSelectedNode = ctrl.GetCachedPolicyGroupsView();
            Assert.NotSame(afterRestoreBuiltin, afterSelectedNode);
            Assert.Equal(AppConstants.ProxyGroup, afterSelectedNode.Single(g => g.Name == "Streaming").CurrentOutbound);
            ctrl.Store.SelectedNode = AppConstants.AutoGroup;

            // 6. Core.IsRunning and _lastProxyStates reference changes invalidate cache
            var isRunning = true;
            ctrl.IsCoreRunningOverrideForTest = () => isRunning;
            var states1 = new Dictionary<string, ClashProxyState>(StringComparer.Ordinal)
            {
                ["Streaming"] = new ClashProxyState { Name = "Streaming", Type = "Selector", Now = "HK-01" }
            };
            ctrl.SetLastProxyStatesForTest(states1);
            var live1 = ctrl.GetCachedPolicyGroupsView();
            Assert.Equal("HK-01", live1.Single(g => g.Name == "Streaming").CurrentOutbound);

            var states2 = new Dictionary<string, ClashProxyState>(StringComparer.Ordinal)
            {
                ["Streaming"] = new ClashProxyState { Name = "Streaming", Type = "Selector", Now = "JP-01" }
            };
            ctrl.SetLastProxyStatesForTest(states2);
            var live2 = ctrl.GetCachedPolicyGroupsView();
            Assert.NotSame(live1, live2);
            Assert.Equal("JP-01", live2.Single(g => g.Name == "Streaming").CurrentOutbound);

            // 7. ClearLiveViewCaches clears cached view and _lastProxyStates
            ctrl.ClearLiveViewCaches();
            var inferBeforePostClear = PolicyGroupNormalizer.InferRuleGroupModesCallCountForTest;
            var afterClear = ctrl.GetCachedPolicyGroupsView();
            Assert.NotSame(live2, afterClear);
            Assert.Equal(inferBeforePostClear + 1, PolicyGroupNormalizer.InferRuleGroupModesCallCountForTest);

            // 8. Preloaded active profile avoids a second profile clone on cold build
            ctrl.ClearLiveViewCaches();
            var preloaded = ctrl.GetEffectiveActiveProfile();
            var clonesBeforePreloaded = ctrl.Store.SubscriptionCacheCloneCountForTest;
            var inferBeforePreloaded = PolicyGroupNormalizer.InferRuleGroupModesCallCountForTest;
            var withPreloaded = ctrl.GetCachedPolicyGroupsView(preloaded);
            Assert.Equal(2, withPreloaded.Count);
            Assert.Equal(clonesBeforePreloaded, ctrl.Store.SubscriptionCacheCloneCountForTest);
            Assert.Equal(inferBeforePreloaded + 1, PolicyGroupNormalizer.InferRuleGroupModesCallCountForTest);
            Assert.Same(withPreloaded, ctrl.GetCachedPolicyGroupsView());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TrayContextMenuSession_NonReentrantAndCleansUpOnBackgroundDispatchAndUiErrors()
    {
        var session = new TrayContextMenuSession();

        // 1. Duplicate triggers are ignored while background work or UI presentation is active
        var bgEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowBgFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUiFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shownSnapshots = new List<string>();

        Assert.True(session.TryBegin(
            () =>
            {
                bgEntered.TrySetResult();
                allowBgFinish.Task.GetAwaiter().GetResult();
                return "snap-1";
            },
            action =>
            {
                _ = Task.Run(action);
                return true;
            },
            snap =>
            {
                uiEntered.TrySetResult();
                allowUiFinish.Task.GetAwaiter().GetResult();
                shownSnapshots.Add(snap);
                uiFinished.TrySetResult();
            }));

        await bgEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(session.IsActive);
        Assert.False(session.TryBegin(() => "dup-bg", _ => true, _ => { }));

        allowBgFinish.TrySetResult();
        await uiEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(session.IsActive);
        Assert.False(session.TryBegin(() => "dup-ui", _ => true, _ => { }));

        allowUiFinish.TrySetResult();
        await uiFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(SpinWait.SpinUntil(() => !session.IsActive, TimeSpan.FromSeconds(5)));
        Assert.Equal(["snap-1"], shownSnapshots);

        // 2. Background exception resets session gate cleanly
        var bgError = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(session.TryBegin<string>(
            () => throw new InvalidOperationException("bg-boom"),
            _ => true,
            _ => { },
            ex => bgError.TrySetResult(ex)));
        var caughtBg = await bgError.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("bg-boom", caughtBg.Message);
        Assert.True(SpinWait.SpinUntil(() => !session.IsActive, TimeSpan.FromSeconds(5)));

        // 3. Dispatcher TryEnqueue returning false resets session gate cleanly
        var enqueueRejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(session.TryBegin(
            () => "snap-rejected",
            _ =>
            {
                enqueueRejected.TrySetResult();
                return false;
            },
            _ => Assert.Fail("UI callback should not run when TryEnqueue returns false")));
        await enqueueRejected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(SpinWait.SpinUntil(() => !session.IsActive, TimeSpan.FromSeconds(5)));

        // 4. Dispatcher TryEnqueue throwing resets session gate cleanly
        var dispatchError = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(session.TryBegin(
            () => "snap-dispatch-throw",
            _ => throw new InvalidOperationException("dispatch-boom"),
            _ => { },
            ex => dispatchError.TrySetResult(ex)));
        var caughtDispatch = await dispatchError.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("dispatch-boom", caughtDispatch.Message);
        Assert.True(SpinWait.SpinUntil(() => !session.IsActive, TimeSpan.FromSeconds(5)));

        // 5. UI menu presentation throwing resets session gate cleanly
        var uiError = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(session.TryBegin(
            () => "snap-ui-throw",
            action =>
            {
                action();
                return true;
            },
            _ => throw new InvalidOperationException("ui-boom"),
            ex => uiError.TrySetResult(ex)));
        var caughtUi = await uiError.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ui-boom", caughtUi.Message);
        Assert.True(SpinWait.SpinUntil(() => !session.IsActive, TimeSpan.FromSeconds(5)));

        // 6. Session remains usable after all error paths
        var recovered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(session.TryBegin(
            () => "snap-recovered",
            action =>
            {
                action();
                return true;
            },
            snap => recovered.TrySetResult(snap)));
        Assert.Equal("snap-recovered", await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(SpinWait.SpinUntil(() => !session.IsActive, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void ProfilesView_Refresh_SkipsSubscriptionListAndHistoryHasOnLocalSubTab_Regression()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Dart.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var profilesViewPath = Path.Combine(dir!.FullName, "src", "Dart.App", "Views", "ProfilesView.cs");
        var source = File.ReadAllText(profilesViewPath);

        var refreshStart = source.IndexOf("private void Refresh()", StringComparison.Ordinal);
        Assert.True(refreshStart >= 0, "Could not locate Refresh() in ProfilesView.cs.");
        var refreshEnd = source.IndexOf("private bool MatchesSubOrder(", refreshStart, StringComparison.Ordinal);
        Assert.True(refreshEnd > refreshStart, "Could not locate end of Refresh() in ProfilesView.cs.");
        var refreshBody = source[refreshStart..refreshEnd];

        var localBranchIdx = refreshBody.IndexOf("if (_activeSubTab == \"local\")", StringComparison.Ordinal);
        Assert.True(localBranchIdx >= 0, "Expected Refresh() to guard on _activeSubTab == \"local\".");
        var listSubsIdx = refreshBody.IndexOf("Ctrl.Store.ListSubscriptions(", StringComparison.Ordinal);
        Assert.True(listSubsIdx > localBranchIdx, "Expected ListSubscriptions to appear after the local sub-tab branch.");
        var historyHasIdx = refreshBody.IndexOf("Ctrl.History.Has(", StringComparison.Ordinal);
        Assert.True(historyHasIdx > localBranchIdx, "Expected Ctrl.History.Has to appear after the local sub-tab branch.");

        var localSegment = refreshBody[localBranchIdx..listSubsIdx];
        Assert.Contains("RenderLocalNodes(en);", localSegment, StringComparison.Ordinal);
        Assert.Contains("return;", localSegment, StringComparison.Ordinal);
        Assert.DoesNotContain("Ctrl.History.Has(", localSegment, StringComparison.Ordinal);
        Assert.DoesNotContain("SyncStaticList(_cardsStack", localSegment, StringComparison.Ordinal);
        Assert.DoesNotContain("ProfilesRenderHelper.ReconcileKeyedSlots(", localSegment, StringComparison.Ordinal);
    }

    [Fact]
    public void UiKit_DragAndDropHelpers_SharedByDashboardAndProfilesViews_Regression()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Dart.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var uiKitSource = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Dart.App", "Helpers", "UiKit.cs"));
        var dashboardSource = File.ReadAllText(Path.Combine(dir.FullName, "src", "Dart.App", "Views", "DashboardView.cs"));
        var profilesSource = File.ReadAllText(Path.Combine(dir.FullName, "src", "Dart.App", "Views", "ProfilesView.cs"));

        Assert.Contains("using Windows.Storage;", uiKitSource, StringComparison.Ordinal);
        Assert.Contains("public static void HandleImportDragOver(DragEventArgs e, string caption)", uiKitSource, StringComparison.Ordinal);

        var extractStart = uiKitSource.IndexOf("public static async Task<(List<string>? Paths, string? Text, bool BadStorage)> ExtractDropPayloadAsync(", StringComparison.Ordinal);
        Assert.True(extractStart >= 0, "Could not locate ExtractDropPayloadAsync in UiKit.cs.");
        var extractEnd = uiKitSource.IndexOf("public static void TryOpenShellTarget(", extractStart, StringComparison.Ordinal);
        Assert.True(extractEnd > extractStart, "Could not locate end of ExtractDropPayloadAsync in UiKit.cs.");
        var extractBody = uiKitSource[extractStart..extractEnd];

        var deferralIdx = extractBody.IndexOf("e.GetDeferral()", StringComparison.Ordinal);
        var firstAwaitIdx = extractBody.IndexOf("await ", StringComparison.Ordinal);
        Assert.True(deferralIdx >= 0 && firstAwaitIdx > deferralIdx, "ExtractDropPayloadAsync must call e.GetDeferral() synchronously before the first await.");
        Assert.Contains("finally { def.Complete(); }", extractBody, StringComparison.Ordinal);

        foreach (var (name, source) in new[] { ("DashboardView.cs", dashboardSource), ("ProfilesView.cs", profilesSource) })
        {
            Assert.Contains("HandleImportDragOver(", source, StringComparison.Ordinal);
            Assert.Contains("ExtractDropPayloadAsync(", source, StringComparison.Ordinal);
            Assert.DoesNotContain("StandardDataFormats", source, StringComparison.Ordinal);
            Assert.DoesNotContain("DataPackageOperation", source, StringComparison.Ordinal);
            Assert.DoesNotContain("GetStorageItemsAsync", source, StringComparison.Ordinal);
            Assert.DoesNotContain("GetDeferral(", source, StringComparison.Ordinal);
            Assert.DoesNotContain("using Windows.ApplicationModel.DataTransfer;", source, StringComparison.Ordinal);
            Assert.DoesNotContain("using Windows.Storage;", source, StringComparison.Ordinal);
            Assert.True(source.Contains("finally { _is", StringComparison.Ordinal), $"{name} must reset its re-entrancy guard in finally.");
        }
    }

    [Fact]
    public void SearchDebounceGate_CoalescesRapidKeystrokes_FlushesImmediately_AndCancelsCleanly()
    {
        var callbackCount = 0;
        var starts = 0;
        var stops = 0;
        var gate = new SearchDebounceGate(() => callbackCount++, () => starts++, () => stops++);

        Assert.Equal(150, SearchDebounceGate.DefaultDelayMs);
        Assert.False(gate.IsPending);

        // 1. 10 rapid keystrokes coalesce into 1 callback when timer elapses
        for (var i = 0; i < 10; i++)
            gate.Schedule();

        Assert.True(gate.IsPending);
        Assert.Equal(10, starts);
        Assert.Equal(10, stops);
        Assert.Equal(0, callbackCount);

        gate.OnTimerTick();
        Assert.False(gate.IsPending);
        Assert.Equal(1, callbackCount);

        // Extra stale tick does nothing
        gate.OnTimerTick();
        Assert.Equal(1, callbackCount);

        // 2. FlushNow cancels pending timer and executes immediately; subsequent stale tick is ignored
        gate.Schedule();
        Assert.True(gate.IsPending);
        gate.FlushNow();
        Assert.False(gate.IsPending);
        Assert.Equal(2, callbackCount);
        gate.OnTimerTick();
        Assert.Equal(2, callbackCount);

        // 3. Cancel prevents pending callback from firing on tick, and gate remains reusable
        gate.Schedule();
        Assert.True(gate.IsPending);
        gate.Cancel();
        Assert.False(gate.IsPending);
        gate.OnTimerTick();
        Assert.Equal(2, callbackCount);

        gate.Schedule();
        gate.OnTimerTick();
        Assert.Equal(3, callbackCount);
    }

    [Fact]
    public async Task BackgroundWorkSlot_SupersedesInFlightWork_AndRejectsStaleResults()
    {
        var slot = new BackgroundWorkSlot();
        var (seq1, cts1) = slot.Begin("query-1");
        Assert.True(slot.IsActive);
        Assert.True(slot.IsRunning("query-1"));
        Assert.False(cts1.IsCancellationRequested);

        var (seq2, cts2) = slot.Begin("query-2");
        Assert.True(seq2 > seq1);
        Assert.True(cts1.IsCancellationRequested);
        Assert.False(cts2.IsCancellationRequested);
        Assert.True(slot.IsRunning("query-2"));
        Assert.False(slot.IsRunning("query-1"));

        var committed = new List<string>();
        var staleTask = Task.Run(() => "result-1");
        var freshTask = Task.Run(() => "result-2");

        var staleResult = await staleTask;
        if (!cts1.IsCancellationRequested && seq1 == slot.Seq)
            committed.Add(staleResult);
        Assert.False(slot.Complete(cts1));

        var freshResult = await freshTask;
        if (!cts2.IsCancellationRequested && seq2 == slot.Seq)
            committed.Add(freshResult);
        Assert.True(slot.Complete(cts2));

        Assert.Single(committed);
        Assert.Equal("result-2", committed[0]);
        Assert.False(slot.IsActive);

        // Canceling an active slot prevents commit even before Complete
        var (seq3, cts3) = slot.Begin("query-3");
        slot.Cancel();
        Assert.True(cts3.IsCancellationRequested);
        Assert.NotEqual(seq3, slot.Seq);
        Assert.False(slot.Complete(cts3));
    }

    [Fact]
    public void LiveRuleFilter_MatchesQuery_Threshold_AndHonorsCancellation()
    {
        var rules = new List<RuleDisplayItem>
        {
            new(1, "domain-suffix", "api.example.com", "Proxy"),
            new(2, "ip-cidr", "10.0.0.0/8", "DIRECT"),
            new(3, "process-name", "ads.exe", "REJECT"),
            new(4, "geosite", "cn", "DIRECT")
        };

        Assert.True(LiveRuleFilter.MatchesQuery(rules[0], "EXAMPLE"));
        Assert.True(LiveRuleFilter.MatchesQuery(rules[1], "ip-cidr"));
        Assert.True(LiveRuleFilter.MatchesQuery(rules[2], "reject"));
        Assert.False(LiveRuleFilter.MatchesQuery(rules[3], "nonexistent"));

        Assert.Equal(500, LiveRuleFilter.AsyncOffloadThreshold);
        Assert.False(LiveRuleFilter.ShouldOffloadFullScan(500, isPrefixNarrowing: false));
        Assert.True(LiveRuleFilter.ShouldOffloadFullScan(501, isPrefixNarrowing: false));
        Assert.False(LiveRuleFilter.ShouldOffloadFullScan(50_000, isPrefixNarrowing: true));

        var directMatches = LiveRuleFilter.FilterRules(rules, catId: 1, query: "cn");
        Assert.Single(directMatches);
        Assert.Equal(4, directMatches[0].Index);

        var allMatches = LiveRuleFilter.FilterRules(rules, catId: 255, query: "x");
        Assert.Equal([1, 3], allMatches.Select(static r => r.Index).ToArray());

        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            LiveRuleFilter.FilterRules(rules, catId: 255, query: "a", canceledCts.Token));
    }

    [Fact]
    public void SearchViews_UseSharedDebouncer_AndAsyncProjection_Regression()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Dart.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var viewsDir = Path.Combine(dir!.FullName, "src", "Dart.App", "Views");
        var shellSrc = File.ReadAllText(Path.Combine(viewsDir, "ShellPageBase.cs"));
        var connsSrc = File.ReadAllText(Path.Combine(viewsDir, "ConnectionsView.cs"));
        var nodesSrc = File.ReadAllText(Path.Combine(viewsDir, "NodesView.cs"));
        var rulesSrc = File.ReadAllText(Path.Combine(viewsDir, "RulesView.cs"));
        var logsSrc = File.ReadAllText(Path.Combine(viewsDir, "LogsView.cs"));

        Assert.Contains("SearchDebouncer.HandleTextChanged(", shellSrc, StringComparison.Ordinal);
        Assert.Contains("SearchDebouncer.FlushNow()", shellSrc, StringComparison.Ordinal);
        Assert.Contains("SearchDebouncer?.Cancel()", shellSrc, StringComparison.Ordinal);

        Assert.Contains("ScheduleSnapshotProjection(", connsSrc, StringComparison.Ordinal);
        Assert.Contains("ProjectAndApplySnapshotAsync(", connsSrc, StringComparison.Ordinal);
        Assert.Contains("_projectionWork.Cancel()", connsSrc, StringComparison.Ordinal);

        Assert.Contains("_searchDebouncer", nodesSrc, StringComparison.Ordinal);
        Assert.Contains("CancelSearchDebounce()", nodesSrc, StringComparison.Ordinal);

        Assert.Contains("_searchDebouncer.HandleTextChanged(", rulesSrc, StringComparison.Ordinal);
        Assert.Contains("LiveRuleFilter.ShouldOffloadFullScan(", rulesSrc, StringComparison.Ordinal);
        Assert.Contains("LiveRuleFilter.FilterRules(", rulesSrc, StringComparison.Ordinal);
        Assert.Contains("_filterWork.Cancel()", rulesSrc, StringComparison.Ordinal);

        Assert.Contains("_searchDebouncer.HandleTextChanged(", logsSrc, StringComparison.Ordinal);
        Assert.Contains("_searchDebouncer?.Cancel()", logsSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void PolicyGroupRenderHelper_ComputeStructuralHash_StableUnderTransientChanges_InvalidatesOnStructureChanges()
    {
        static List<PolicyGroupViewItem> MakeGroups(int groupCount, int choicesPerGroup)
        {
            var list = new List<PolicyGroupViewItem>(groupCount);
            for (var g = 0; g < groupCount; g++)
            {
                var choices = new List<string>(choicesPerGroup);
                for (var c = 0; c < choicesPerGroup; c++)
                    choices.Add($"Node-{g:00}-{c:000}");
                list.Add(new PolicyGroupViewItem
                {
                    Name = $"Group-{g:00}",
                    Type = g % 5 == 0 ? "url-test" : "select",
                    OverrideMode = "source",
                    Selectable = g % 5 != 0,
                    CurrentOutbound = choices[0],
                    Choices = choices
                });
            }
            return list;
        }

        var groups = MakeGroups(30, 200);
        var baseline = PolicyGroupRenderHelper.ComputeStructuralHash(groups, en: false, themeKey: 1);

        // Transient state changes (OverrideMode, CurrentOutbound) must keep structural hash identical
        groups[1].OverrideMode = "proxy";
        groups[2].OverrideMode = "direct";
        groups[3].OverrideMode = "reject";
        groups[1].CurrentOutbound = "Node-01-199";
        Assert.Equal(baseline, PolicyGroupRenderHelper.ComputeStructuralHash(groups, en: false, themeKey: 1));

        // CanExpand reflects Selectable + OverrideMode == "source" + Choices.Count > 0
        Assert.False(PolicyGroupRenderHelper.CanExpand(groups[0])); // Selectable == false
        Assert.False(PolicyGroupRenderHelper.CanExpand(groups[1])); // OverrideMode == "proxy"
        Assert.True(PolicyGroupRenderHelper.CanExpand(groups[4]));  // Selectable && source && choices > 0
        groups[1].OverrideMode = "source";
        Assert.True(PolicyGroupRenderHelper.CanExpand(groups[1]));

        // Structural changes must invalidate hash
        Assert.NotEqual(baseline, PolicyGroupRenderHelper.ComputeStructuralHash(groups, en: true, themeKey: 1));
        Assert.NotEqual(baseline, PolicyGroupRenderHelper.ComputeStructuralHash(groups, en: false, themeKey: 2));

        var renamed = MakeGroups(30, 200);
        renamed[10].Name = "Group-10-Renamed";
        Assert.NotEqual(baseline, PolicyGroupRenderHelper.ComputeStructuralHash(renamed, en: false, themeKey: 1));

        var retyped = MakeGroups(30, 200);
        retyped[10].Type = "fallback";
        Assert.NotEqual(baseline, PolicyGroupRenderHelper.ComputeStructuralHash(retyped, en: false, themeKey: 1));

        var flippedSelectable = MakeGroups(30, 200);
        flippedSelectable[10].Selectable = !flippedSelectable[10].Selectable;
        Assert.NotEqual(baseline, PolicyGroupRenderHelper.ComputeStructuralHash(flippedSelectable, en: false, themeKey: 1));

        var reorderedGroups = MakeGroups(30, 200);
        (reorderedGroups[0], reorderedGroups[1]) = (reorderedGroups[1], reorderedGroups[0]);
        Assert.NotEqual(baseline, PolicyGroupRenderHelper.ComputeStructuralHash(reorderedGroups, en: false, themeKey: 1));

        var choiceAdded = MakeGroups(30, 200);
        choiceAdded[5].Choices.Add("Node-Extra");
        Assert.NotEqual(baseline, PolicyGroupRenderHelper.ComputeStructuralHash(choiceAdded, en: false, themeKey: 1));

        var choiceMutated = MakeGroups(30, 200);
        choiceMutated[5].Choices[199] = "Node-05-Modified";
        Assert.NotEqual(baseline, PolicyGroupRenderHelper.ComputeStructuralHash(choiceMutated, en: false, themeKey: 1));

        var choiceReordered = MakeGroups(30, 200);
        (choiceReordered[5].Choices[0], choiceReordered[5].Choices[1]) =
            (choiceReordered[5].Choices[1], choiceReordered[5].Choices[0]);
        Assert.NotEqual(baseline, PolicyGroupRenderHelper.ComputeStructuralHash(choiceReordered, en: false, themeKey: 1));

        var fewerGroups = MakeGroups(29, 200);
        Assert.NotEqual(baseline, PolicyGroupRenderHelper.ComputeStructuralHash(fewerGroups, en: false, themeKey: 1));
    }

    private sealed class FakeRuleCard(string id, string label)
    {
        public string Id { get; } = id;
        public string Label { get; set; } = label;
        public int UpdateCount { get; set; }
    }

    [Fact]
    public void RuleCardRenderHelper_Fingerprints_UseDisplayedFieldsOnly_AndIgnoreNonPreviewEntries()
    {
        var structured = new LocalRuleRecord
        {
            Id = "lr-1",
            Name = "Work Domains",
            Enabled = true,
            Mode = "structured",
            MatchType = "domain_suffix",
            Target = "proxy",
            Values = ["a.com", "b.com", "c.com", "d.com", "e.com", "f.com"]
        };
        var fpBase = RuleCardRenderHelper.ComputeLocalRuleCardFingerprint(structured);

        // Mutating an entry beyond the 4-item preview slice (same count) must NOT change fingerprint
        structured.Values[4] = "e-changed.com";
        structured.Values[5] = "f-changed.com";
        Assert.Equal(fpBase, RuleCardRenderHelper.ComputeLocalRuleCardFingerprint(structured));

        // Mutating an entry inside the preview slice or changing count/displayed metadata MUST change fingerprint
        structured.Values[3] = "d-changed.com";
        var fpPreviewChanged = RuleCardRenderHelper.ComputeLocalRuleCardFingerprint(structured);
        Assert.NotEqual(fpBase, fpPreviewChanged);

        structured.Values.Add("g.com");
        Assert.NotEqual(fpPreviewChanged, RuleCardRenderHelper.ComputeLocalRuleCardFingerprint(structured));

        var fpBeforeToggle = RuleCardRenderHelper.ComputeLocalRuleCardFingerprint(structured);
        structured.Enabled = false;
        Assert.NotEqual(fpBeforeToggle, RuleCardRenderHelper.ComputeLocalRuleCardFingerprint(structured));

        var rawRule = new LocalRuleRecord
        {
            Id = "lr-2",
            Name = "Raw Rules",
            Enabled = true,
            Mode = "text",
            MatchType = "domain_suffix",
            Target = "direct",
            Rules = ["DOMAIN,a.com,DIRECT", "DOMAIN,b.com,DIRECT", "DOMAIN,c.com,DIRECT", "DOMAIN,d.com,DIRECT"]
        };
        var fpRawBase = RuleCardRenderHelper.ComputeLocalRuleCardFingerprint(rawRule);
        rawRule.Rules[3] = "DOMAIN,d-changed.com,DIRECT";
        Assert.Equal(fpRawBase, RuleCardRenderHelper.ComputeLocalRuleCardFingerprint(rawRule));
        rawRule.Rules[2] = "DOMAIN,c-changed.com,DIRECT";
        Assert.NotEqual(fpRawBase, RuleCardRenderHelper.ComputeLocalRuleCardFingerprint(rawRule));

        var remote = new CustomRuleSetMetadata
        {
            Id = "crs-1",
            Name = "Remote Set",
            Enabled = true,
            Target = "proxy",
            Count = 120,
            Url = "https://example.com/rules.yaml",
            Error = null,
            AutoUpdateMinutes = 60,
            MetadataRevision = 1,
            ContentRevision = 1,
            UpdatedAt = 1000
        };
        var fpRemoteBase = RuleCardRenderHelper.ComputeRemoteRuleSetCardFingerprint(remote);
        remote.Error = "timeout";
        Assert.NotEqual(fpRemoteBase, RuleCardRenderHelper.ComputeRemoteRuleSetCardFingerprint(remote));
        remote.Error = null;
        remote.Enabled = false;
        Assert.NotEqual(fpRemoteBase, RuleCardRenderHelper.ComputeRemoteRuleSetCardFingerprint(remote));
        remote.Enabled = true;
        remote.Count = 125;
        Assert.NotEqual(fpRemoteBase, RuleCardRenderHelper.ComputeRemoteRuleSetCardFingerprint(remote));
    }

    [Fact]
    public void KeyedCardReconciler_HandlesNoOp_SingleEdit_Insert_Delete_Reorder_Empty_AndThemeLangInvalidation()
    {
        var reconciler = new KeyedCardReconciler<FakeRuleCard>();
        var children = new List<object>();
        var emptyShownCount = 0;

        CardReconcileResult Run(List<LocalRuleRecord> items, RulesListRenderStamp stamp) =>
            reconciler.Reconcile(
                items,
                stamp,
                static r => r.Id,
                RuleCardRenderHelper.ComputeLocalRuleCardFingerprint,
                r => new FakeRuleCard(r.Id, r.Name),
                static (card, r) => { card.Label = r.Name; card.UpdateCount++; },
                (idx, card) => children.Insert(idx, card),
                idx => children.RemoveAt(idx),
                (fromIdx, toIdx) =>
                {
                    var el = children[fromIdx];
                    children.RemoveAt(fromIdx);
                    children.Insert(toIdx, el);
                },
                () => children.Clear(),
                () => { emptyShownCount++; children.Add("EMPTY"); },
                () => children.Count);

        static LocalRuleRecord MakeRule(string id, string name, bool enabled = true) => new()
        {
            Id = id,
            Name = name,
            Enabled = enabled,
            Mode = "structured",
            MatchType = "domain_suffix",
            Target = "proxy",
            Values = [$"{id}.example.com"]
        };

        // 1. Initial render (empty -> shows empty panel)
        var rEmpty = Run([], new("en", 1, 1, 1));
        Assert.False(rEmpty.Skipped);
        Assert.True(reconciler.ShowingEmpty);
        Assert.Single(children);
        Assert.Equal(1, emptyShownCount);

        // 2. No-op refresh on empty list skips immediately
        var rEmptySkip = Run([], new("en", 1, 1, 1));
        Assert.True(rEmptySkip.Skipped);
        Assert.Equal(1, emptyShownCount);

        // 3. Transition from empty to 3 items
        var items = new List<LocalRuleRecord> { MakeRule("r1", "One"), MakeRule("r2", "Two"), MakeRule("r3", "Three") };
        var rInit = Run(items, new("en", 1, 1, 2));
        Assert.False(rInit.Skipped);
        Assert.False(rInit.FullRebuild);
        Assert.Equal(3, rInit.Created);
        Assert.Equal(0, rInit.Updated);
        Assert.False(reconciler.ShowingEmpty);
        Assert.Equal(3, children.Count);

        var card1 = (FakeRuleCard)children[0];
        var card2 = (FakeRuleCard)children[1];
        var card3 = (FakeRuleCard)children[2];

        // 4. Unchanged stamp -> O(1) skip
        var rSkip = Run(items, new("en", 1, 1, 2));
        Assert.True(rSkip.Skipped);
        Assert.Equal(0, rSkip.Created + rSkip.Updated + rSkip.Removed + rSkip.Moved);

        // 5. Single-item edit -> updates only card2 in place, preserves ReferenceEquals for all 3
        items[1].Name = "Two Edited";
        var rEdit = Run(items, new("en", 1, 1, 3));
        Assert.False(rEdit.Skipped);
        Assert.False(rEdit.FullRebuild);
        Assert.Equal(0, rEdit.Created);
        Assert.Equal(1, rEdit.Updated);
        Assert.Equal(0, rEdit.Removed);
        Assert.Equal(0, rEdit.Moved);
        Assert.Same(card1, children[0]);
        Assert.Same(card2, children[1]);
        Assert.Same(card3, children[2]);
        Assert.Equal(0, card1.UpdateCount);
        Assert.Equal(1, card2.UpdateCount);
        Assert.Equal("Two Edited", card2.Label);
        Assert.Equal(0, card3.UpdateCount);

        // 6. Insert new item in the middle -> creates only 1 card, preserves existing 3
        items.Insert(1, MakeRule("r4", "Four"));
        var rInsert = Run(items, new("en", 1, 1, 4));
        Assert.Equal(1, rInsert.Created);
        Assert.Equal(0, rInsert.Updated);
        Assert.Equal(0, rInsert.Removed);
        Assert.Equal(0, rInsert.Moved);
        Assert.Equal(4, children.Count);
        Assert.Same(card1, children[0]);
        var card4 = (FakeRuleCard)children[1];
        Assert.Same(card2, children[2]);
        Assert.Same(card3, children[3]);

        // 7. Delete item -> removes only 1 card, preserves remaining 3
        items.RemoveAt(2); // removes r2
        var rDelete = Run(items, new("en", 1, 1, 5));
        Assert.Equal(0, rDelete.Created);
        Assert.Equal(0, rDelete.Updated);
        Assert.Equal(1, rDelete.Removed);
        Assert.Equal(0, rDelete.Moved);
        Assert.Equal(3, children.Count);
        Assert.Same(card1, children[0]);
        Assert.Same(card4, children[1]);
        Assert.Same(card3, children[2]);

        // 8. Reorder items -> moves without recreating cards
        items = [items[2], items[0], items[1]]; // r3, r1, r4
        var rReorder = Run(items, new("en", 1, 1, 6));
        Assert.Equal(0, rReorder.Created);
        Assert.Equal(0, rReorder.Updated);
        Assert.Equal(0, rReorder.Removed);
        Assert.True(rReorder.Moved > 0);
        Assert.Same(card3, children[0]);
        Assert.Same(card1, children[1]);
        Assert.Same(card4, children[2]);

        // 9. Language change -> full rebuild (fresh card instances)
        var rLang = Run(items, new("zh", 1, 1, 6));
        Assert.True(rLang.FullRebuild);
        Assert.Equal(3, rLang.Created);
        Assert.NotSame(card3, children[0]);
        var card3Zh = (FakeRuleCard)children[0];

        // 10. Theme change -> full rebuild (fresh card instances)
        var rTheme = Run(items, new("zh", 2, 1, 6));
        Assert.True(rTheme.FullRebuild);
        Assert.Equal(3, rTheme.Created);
        Assert.NotSame(card3Zh, children[0]);

        // 11. Transition back to empty -> clears and shows empty panel
        var rBackEmpty = Run([], new("zh", 2, 1, 7));
        Assert.Equal(3, rBackEmpty.Removed);
        Assert.True(reconciler.ShowingEmpty);
        Assert.Single(children);
        Assert.Equal("EMPTY", children[0]);
    }

    [Fact]
    public void AppStore_CustomRuleSetsVersion_AndCounts_UpdateOnMutations()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dart-rules-ver-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new AppStore(tempDir);
            Assert.Equal(0, store.LocalRulesCount);
            Assert.Equal(0, store.CustomRuleSetsCount);
            var v0 = store.CustomRuleSetsVersion;
            var lrRev0 = store.LocalRulesRevision;

            store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "lr-a", Name = "A", Mode = "structured", MatchType = "domain_suffix", Target = "proxy", Values = ["a.com"]
            });
            Assert.Equal(1, store.LocalRulesCount);
            Assert.True(store.LocalRulesRevision > lrRev0);
            Assert.Equal(v0, store.CustomRuleSetsVersion);

            store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "crs-a", Name = "Set A", Url = "https://example.com/a.yaml", Target = "proxy", Enabled = true,
                Rules = ["DOMAIN-SUFFIX,a.com,Proxy"]
            });
            Assert.Equal(1, store.CustomRuleSetsCount);
            var v1 = store.CustomRuleSetsVersion;
            Assert.True(v1 > v0);

            Assert.True(store.TryBeginCustomRuleSetRefresh("crs-a", 123456, out var ticket));
            Assert.True(store.TryCommitCustomRuleSetRefresh(ticket, ["DOMAIN-SUFFIX,b.com,Proxy"], null, 123457, out _, out _, out _));
            var v2 = store.CustomRuleSetsVersion;
            Assert.True(v2 > v1);

            Assert.True(store.RemoveCustomRuleSet("crs-a"));
            Assert.Equal(0, store.CustomRuleSetsCount);
            Assert.True(store.CustomRuleSetsVersion > v2);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RulesView_UsesKeyedReconciliation_NoSyncStaticList_AndNoFullRuleLineHashing_Regression()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Dart.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var rulesSrc = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Dart.App", "Views", "RulesView.cs"));

        Assert.DoesNotContain("SyncStaticList(", rulesSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("foreach (var x in r.Rules)", rulesSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("foreach (var x in r.Values)", rulesSrc, StringComparison.Ordinal);

        Assert.Contains("Ctrl.Store.LocalRulesRevision", rulesSrc, StringComparison.Ordinal);
        Assert.Contains("Ctrl.Store.CustomRuleSetsVersion", rulesSrc, StringComparison.Ordinal);
        Assert.Contains("Ctrl.Store.StoreEpoch", rulesSrc, StringComparison.Ordinal);
        Assert.Contains("_localReconciler.ShouldSkip(", rulesSrc, StringComparison.Ordinal);
        Assert.Contains("_remoteReconciler.ShouldSkip(", rulesSrc, StringComparison.Ordinal);
        Assert.Contains("RuleCardRenderHelper.ComputeLocalRuleCardFingerprint", rulesSrc, StringComparison.Ordinal);
        Assert.Contains("RuleCardRenderHelper.ComputeRemoteRuleSetCardFingerprint", rulesSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void ProfilesRenderHelper_StructuralAndStateHashes_DecoupleListStructureFromPerCardState()
    {
        var subs = new List<SubscriptionMetadata>(500);
        for (var i = 0; i < 500; i++)
        {
            subs.Add(new SubscriptionMetadata
            {
                Id = $"sub-{i:000}",
                Name = $"Subscription {i}",
                Url = $"https://example.com/sub/{i}",
                NodeCount = 40 + (i % 20),
                ProviderCount = i % 3,
                AutoUpdateMinutes = i % 2 == 0 ? 60 : 0,
                UpdatedAt = 1_700_000_000L + i,
                WebPageUrl = i % 4 == 0 ? $"https://panel.example.com/{i}" : null,
                UserInfo = new SubscriptionUserInfo { Upload = 1024L * i, Download = 4096L * i, Total = 10_000_000_000L, Expire = 1_800_000_000L }
            });
        }

        var subStructBase = ProfilesRenderHelper.ComputeSubscriptionsStructuralHash(subs, "en", themeKey: 1);
        var subState0Base = ProfilesRenderHelper.ComputeSubscriptionStateHash(subs[0], isActive: true, isUpdating: false, dropDiag: null);
        var subState1Base = ProfilesRenderHelper.ComputeSubscriptionStateHash(subs[1], isActive: false, isUpdating: false, dropDiag: null);

        // Per-card state mutations must not change structural hash
        subs[0].NodeCount += 5;
        subs[0].UpdatedAt += 120;
        subs[0].UpdateViaProxy = true;
        subs[0].OverrideYaml = "rules: []";
        subs[0].UserInfo!.Download += 1024 * 1024;
        Assert.Equal(subStructBase, ProfilesRenderHelper.ComputeSubscriptionsStructuralHash(subs, "en", themeKey: 1));

        // Only the mutated subscription's state hash changes
        Assert.NotEqual(subState0Base, ProfilesRenderHelper.ComputeSubscriptionStateHash(subs[0], isActive: true, isUpdating: false, dropDiag: null));
        Assert.Equal(subState1Base, ProfilesRenderHelper.ComputeSubscriptionStateHash(subs[1], isActive: false, isUpdating: false, dropDiag: null));
        Assert.NotEqual(subState1Base, ProfilesRenderHelper.ComputeSubscriptionStateHash(subs[1], isActive: true, isUpdating: false, dropDiag: null));
        Assert.NotEqual(subState1Base, ProfilesRenderHelper.ComputeSubscriptionStateHash(subs[1], isActive: false, isUpdating: true, dropDiag: null));

        var dropDiag = new NodeDropDiagnostics { Source = "refresh" };
        dropDiag.Record(0, "bad-node", "invalid-port");
        Assert.NotEqual(subState1Base, ProfilesRenderHelper.ComputeSubscriptionStateHash(subs[1], isActive: false, isUpdating: false, dropDiag: dropDiag));

        // Structural changes (lang, theme, reorder, count, id) must invalidate structural hash
        Assert.NotEqual(subStructBase, ProfilesRenderHelper.ComputeSubscriptionsStructuralHash(subs, "zh", themeKey: 1));
        Assert.NotEqual(subStructBase, ProfilesRenderHelper.ComputeSubscriptionsStructuralHash(subs, "en", themeKey: 2));
        (subs[0], subs[1]) = (subs[1], subs[0]);
        Assert.NotEqual(subStructBase, ProfilesRenderHelper.ComputeSubscriptionsStructuralHash(subs, "en", themeKey: 1));
        (subs[0], subs[1]) = (subs[1], subs[0]);
        Assert.NotEqual(subStructBase, ProfilesRenderHelper.ComputeSubscriptionsStructuralHash(subs.GetRange(0, 499), "en", themeKey: 1));

        // Local nodes (2,000 items)
        var nodes = new List<CustomNodeRecord>(2000);
        for (var i = 0; i < 2000; i++)
        {
            nodes.Add(new CustomNodeRecord
            {
                Id = $"node-{i:0000}",
                Enabled = true,
                UpdatedAt = 1_700_000_000L + i,
                Node = new ProxyNode
                {
                    Name = $"Local-{i}",
                    Type = "ss",
                    Server = $"s{i}.example.com",
                    Port = 8388,
                    Cipher = "aes-256-gcm",
                    Password = $"pw-{i}"
                }
            });
        }

        var localStructBase = ProfilesRenderHelper.ComputeLocalNodesStructuralHash(nodes, en: true, themeKey: 1);
        var content0Base = ProfilesRenderHelper.ComputeLocalNodeContentHash(nodes[0].Node);
        var state0Base = ProfilesRenderHelper.ComputeLocalNodeStateHash(nodes[0], content0Base);
        var content1Base = ProfilesRenderHelper.ComputeLocalNodeContentHash(nodes[1].Node);
        var state1Base = ProfilesRenderHelper.ComputeLocalNodeStateHash(nodes[1], content1Base);

        // Toggling Enabled + updating UpdatedAt must keep structural hash and content hash identical,
        // while invalidating only the toggled node's state hash.
        nodes[0].Enabled = false;
        nodes[0].UpdatedAt += 60;
        Assert.Equal(localStructBase, ProfilesRenderHelper.ComputeLocalNodesStructuralHash(nodes, en: true, themeKey: 1));
        Assert.Equal(content0Base, ProfilesRenderHelper.ComputeLocalNodeContentHash(nodes[0].Node));
        Assert.NotEqual(state0Base, ProfilesRenderHelper.ComputeLocalNodeStateHash(nodes[0]));
        Assert.Equal(content1Base, ProfilesRenderHelper.ComputeLocalNodeContentHash(nodes[1].Node));
        Assert.Equal(state1Base, ProfilesRenderHelper.ComputeLocalNodeStateHash(nodes[1]));

        // Editing node content invalidates content hash and state hash
        nodes[1].Node.Password = "updated-pw";
        Assert.NotEqual(content1Base, ProfilesRenderHelper.ComputeLocalNodeContentHash(nodes[1].Node));
        Assert.NotEqual(state1Base, ProfilesRenderHelper.ComputeLocalNodeStateHash(nodes[1]));

        // Language, theme, and structural edits invalidate local structural hash
        Assert.NotEqual(localStructBase, ProfilesRenderHelper.ComputeLocalNodesStructuralHash(nodes, en: false, themeKey: 1));
        Assert.NotEqual(localStructBase, ProfilesRenderHelper.ComputeLocalNodesStructuralHash(nodes, en: true, themeKey: 2));
        Assert.NotEqual(localStructBase, ProfilesRenderHelper.ComputeLocalNodesStructuralHash(nodes.GetRange(0, 1999), en: true, themeKey: 1));
    }

    [Fact]
    public void ProfilesRenderHelper_ReconcileKeyedSlots_PreservesUntouchedSlotsAcrossAddRemoveAndReorder()
    {
        var slots = new List<KeyedTestSlot>();
        var slotById = new Dictionary<string, KeyedTestSlot>(StringComparer.Ordinal);
        var visuals = new List<KeyedTestSlot>();
        var createdCount = 0;
        var syncedCount = 0;

        void Reconcile(IReadOnlyList<(string Id, int Value)> items)
        {
            ProfilesRenderHelper.ReconcileKeyedSlots(
                items, slots, slotById,
                static it => it.Id, static s => s.Id,
                it =>
                {
                    createdCount++;
                    return new KeyedTestSlot(it.Id, it.Value);
                },
                (idx, s) => visuals.Insert(idx, s),
                idx => visuals.RemoveAt(idx),
                (fromIdx, toIdx) =>
                {
                    var el = visuals[fromIdx];
                    visuals.RemoveAt(fromIdx);
                    visuals.Insert(toIdx, el);
                },
                (s, it) =>
                {
                    if (s.Value != it.Value)
                    {
                        s.Value = it.Value;
                        syncedCount++;
                    }
                });
        }

        Reconcile([("a", 1), ("b", 2), ("c", 3)]);
        Assert.Equal(3, createdCount);
        Assert.Equal(3, visuals.Count);
        var slotA = visuals[0];
        var slotB = visuals[1];
        var slotC = visuals[2];

        // Single middle insertion + 1 dirty value
        createdCount = 0;
        syncedCount = 0;
        Reconcile([("a", 1), ("x", 99), ("b", 20), ("c", 3)]);
        Assert.Equal(1, createdCount);
        Assert.Equal(1, syncedCount);
        Assert.Equal(["a", "x", "b", "c"], visuals.Select(static s => s.Id).ToArray());
        Assert.True(ReferenceEquals(slotA, visuals[0]));
        Assert.True(ReferenceEquals(slotB, visuals[2]));
        Assert.True(ReferenceEquals(slotC, visuals[3]));
        Assert.Equal(20, slotB.Value);
        var slotX = visuals[1];

        // Single removal
        createdCount = 0;
        syncedCount = 0;
        Reconcile([("a", 1), ("x", 99), ("c", 3)]);
        Assert.Equal(0, createdCount);
        Assert.Equal(0, syncedCount);
        Assert.Equal(["a", "x", "c"], visuals.Select(static s => s.Id).ToArray());
        Assert.True(ReferenceEquals(slotA, visuals[0]));
        Assert.True(ReferenceEquals(slotX, visuals[1]));
        Assert.True(ReferenceEquals(slotC, visuals[2]));

        // Reorder without creating or destroying slots
        createdCount = 0;
        syncedCount = 0;
        Reconcile([("c", 3), ("a", 1), ("x", 99)]);
        Assert.Equal(0, createdCount);
        Assert.Equal(0, syncedCount);
        Assert.Equal(["c", "a", "x"], visuals.Select(static s => s.Id).ToArray());
        Assert.True(ReferenceEquals(slotC, visuals[0]));
        Assert.True(ReferenceEquals(slotA, visuals[1]));
        Assert.True(ReferenceEquals(slotX, visuals[2]));
    }

    private sealed class KeyedTestSlot(string id, int value)
    {
        public string Id { get; } = id;
        public int Value { get; set; } = value;
    }

    [Fact]
    public void ProfilesView_SourceGuard_UsesProfilesRenderHelperAndKeyedSlots()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Dart.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var profilesSrc = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Dart.App", "Views", "ProfilesView.cs"));
        Assert.Contains("ProfilesRenderHelper.ComputeSubscriptionsStructuralHash(", profilesSrc, StringComparison.Ordinal);
        Assert.Contains("ProfilesRenderHelper.ComputeSubscriptionStateHash(", profilesSrc, StringComparison.Ordinal);
        Assert.Contains("ProfilesRenderHelper.ComputeLocalNodesStructuralHash(", profilesSrc, StringComparison.Ordinal);
        Assert.Contains("ProfilesRenderHelper.ComputeLocalNodeContentHash(", profilesSrc, StringComparison.Ordinal);
        Assert.Contains("ProfilesRenderHelper.ReconcileKeyedSlots(", profilesSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("SyncStaticList(", profilesSrc, StringComparison.Ordinal);
    }
}
