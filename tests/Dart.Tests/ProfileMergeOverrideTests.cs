using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Services;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Xunit;

namespace Dart.Tests;

public sealed class ProfileMergeOverrideTests(ITestOutputHelper output)
{
    private const string BaseSubscriptionYaml = """
        proxies:
          - name: Base-US
            type: ss
            server: 1.2.3.4
            port: 443
            cipher: aes-128-gcm
            password: secret-base-password
          - name: Base-JP
            type: ss
            server: 5.6.7.8
            port: 443
            cipher: aes-128-gcm
            password: secret-base-password
        proxy-providers:
          base-prov:
            type: http
            url: https://example.com/base-prov.yaml
            interval: 3600
            health-check:
              enable: true
              interval: 600
              url: https://www.gstatic.com/generate_204
        proxy-groups:
          - name: Base-Group
            type: select
            proxies:
              - Base-US
              - Base-JP
        rule-providers:
          base-rules:
            type: http
            behavior: domain
            url: https://example.com/base-rules.yaml
            interval: 86400
        hosts:
          base.internal: 10.0.0.1
          shared.internal: 10.0.0.2
        dns:
          enable: true
          nameserver:
            - 223.5.5.5
        rules:
          - DOMAIN-SUFFIX,base.example.com,Base-Group
          - MATCH,PROXY
        """;

    private static HydratedSubscription BuildBaseProfile(string id = "sub-1", string name = "Test Profile")
    {
        var parsed = SubscriptionService.ParseContent(BaseSubscriptionYaml);
        return new HydratedSubscription
        {
            Id = id,
            Name = name,
            Url = "https://example.com/sub.yaml",
            Format = parsed.Format,
            Nodes = parsed.Nodes,
            PolicyGroups = parsed.PolicyGroups,
            ClashRules = parsed.ClashRules,
            ClashRuleProviders = parsed.ClashRuleProviders,
            ClashProxyProviders = parsed.ClashProxyProviders,
            ClashHosts = parsed.ClashHosts,
            ClashDns = parsed.ClashDns,
            Raw = BaseSubscriptionYaml,
            UpdatedAt = 1_700_000_000_000
        };
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dart-override-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void ApplyProfileMergeLayers_PrependAppendListsAndPrecedence_WorksNonDestructively()
    {
        var baseProfile = BuildBaseProfile();
        var originalRaw = baseProfile.Raw;

        const string globalYaml = """
            prepend-rules:
              - DOMAIN-SUFFIX,global-pre.example.com,Global-Group
            append-rules:
              - DOMAIN-SUFFIX,global-app.example.com,DIRECT
            prepend-proxies:
              - name: Global-SOCKS
                type: socks5
                server: 127.0.0.1
                port: 1081
            append-proxies:
              - name: Global-Tail
                type: socks5
                server: 127.0.0.1
                port: 1082
            prepend-proxy-groups:
              - name: Global-Group
                type: select
                proxies:
                  - Global-SOCKS
                  - Base-US
            append-proxy-groups:
              - name: Global-Tail-Group
                type: select
                proxies:
                  - Global-Tail
                  - DIRECT
            """;

        const string profileYaml = """
            prepend-rules:
              - DOMAIN-SUFFIX,profile-pre.example.com,Profile-Group
            append-rules:
              - DOMAIN-SUFFIX,profile-app.example.com,REJECT
            prepend-proxies:
              - name: Profile-SOCKS
                type: socks5
                server: 127.0.0.1
                port: 1083
            prepend-proxy-groups:
              - name: Profile-Group
                type: select
                proxies:
                  - Profile-SOCKS
                  - Global-SOCKS
            """;

        var (merged, overlay) = CoreConfigBuilder.ApplyProfileMergeLayers(
            baseProfile, globalYaml, profileYaml, isEn: true, strictReferenceValidation: true);

        Assert.NotNull(overlay);
        // Base profile must remain untouched
        Assert.Equal(originalRaw, baseProfile.Raw);
        Assert.Equal(2, baseProfile.Nodes.Count);
        Assert.Single(baseProfile.PolicyGroups);

        // Proxy order: Profile prepend -> Global prepend -> Base -> Global append
        Assert.Equal(["Profile-SOCKS", "Global-SOCKS", "Base-US", "Base-JP", "Global-Tail"],
            merged.Nodes.Select(static n => n.Name).ToArray());

        // Group order: Profile prepend -> Global prepend -> Base -> Global append
        Assert.Equal(["Profile-Group", "Global-Group", "Base-Group", "Global-Tail-Group"],
            merged.PolicyGroups.Select(static g => g.Name).ToArray());

        var built = CoreConfigBuilder.Build(merged, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { Language = "en", UseBuiltinRules = false, BlockQuic = false },
            HasGeoData = false,
            ProfileMergeOverlay = overlay
        });

        var rules = built.Rules.ToList();
        var idxProfilePre = rules.IndexOf("DOMAIN-SUFFIX,profile-pre.example.com,Profile-Group");
        var idxGlobalPre = rules.IndexOf("DOMAIN-SUFFIX,global-pre.example.com,Global-Group");
        var idxBase = rules.IndexOf("DOMAIN-SUFFIX,base.example.com,Base-Group");
        var idxGlobalApp = rules.IndexOf("DOMAIN-SUFFIX,global-app.example.com,DIRECT");
        var idxProfileApp = rules.IndexOf("DOMAIN-SUFFIX,profile-app.example.com,REJECT");
        var idxMatch = rules.IndexOf($"MATCH,{AppConstants.ProxyGroup}");

        Assert.True(idxProfilePre >= 0, "Missing profile prepend rule");
        Assert.True(idxGlobalPre > idxProfilePre, "Global prepend should follow profile prepend");
        Assert.True(idxBase > idxGlobalPre, "Base rule should follow global prepend");
        Assert.True(idxGlobalApp > idxBase, "Global append should follow base rule");
        Assert.True(idxProfileApp > idxGlobalApp, "Profile append should follow global append");
        Assert.True(idxMatch > idxProfileApp, "MATCH must remain final rule");
        Assert.Contains("name: Profile-Group", built.Yaml, StringComparison.Ordinal);
        Assert.Contains("name: Global-Group", built.Yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyProfileMergeLayers_DeepMapMerge_DnsHostsSnifferAndProviders()
    {
        var baseProfile = BuildBaseProfile();

        const string globalYaml = """
            hosts:
              shared.internal: 10.0.1.2
              global.internal: 10.0.1.3
            dns:
              nameserver:
                - https://dns.alidns.com/dns-query
              nameserver-policy:
                "+.corp.internal": 10.0.0.53
                "+.global.internal": 10.0.0.54
            sniffer:
              override-destination: false
              sniff:
                TLS:
                  ports:
                    - 443
                    - 8443
                    - 9443
            rule-providers:
              base-rules:
                interval: 43200
              global-rules:
                type: http
                behavior: classical
                url: https://example.com/global-rules.yaml
                interval: 7200
            proxy-providers:
              base-prov:
                interval: 1800
                health-check:
                  interval: 300
              global-prov:
                type: http
                url: https://example.com/global-prov.yaml
                interval: 3600
            """;

        const string profileYaml = """
            hosts:
              shared.internal: 10.0.2.2
              profile.internal:
                - 10.0.2.3
                - 10.0.2.4
            dns:
              nameserver:
                - https://1.1.1.1/dns-query
              nameserver-policy:
                "+.corp.internal": 10.0.0.99
                "+.profile.internal": 8.8.8.8
            sniffer:
              override-destination: true
            rule-providers:
              base-rules:
                interval: 1800
              profile-rules:
                type: http
                behavior: domain
                url: https://example.com/profile-rules.yaml
                interval: 3600
            proxy-providers:
              base-prov:
                health-check:
                  interval: 120
            """;

        var (merged, overlay) = CoreConfigBuilder.ApplyProfileMergeLayers(
            baseProfile, globalYaml, profileYaml, isEn: true, strictReferenceValidation: true);

        // Rule providers recursively merged: base-rules keeps url/behavior from base, interval from profile
        Assert.Equal("https://example.com/base-rules.yaml", merged.ClashRuleProviders["base-rules"].Url);
        Assert.Equal("domain", merged.ClashRuleProviders["base-rules"].Behavior);
        Assert.Equal(1800, merged.ClashRuleProviders["base-rules"].Interval);
        Assert.True(merged.ClashRuleProviders.ContainsKey("global-rules"));
        Assert.True(merged.ClashRuleProviders.ContainsKey("profile-rules"));

        // Proxy providers recursively merged: base-prov keeps url from base, interval from global, health-check.interval from profile, health-check.enable from base
        var baseProv = merged.ClashProxyProviders["base-prov"];
        Assert.Equal("https://example.com/base-prov.yaml", baseProv["url"].GetString());
        Assert.Equal(1800, baseProv["interval"].GetInt32());
        Assert.True(baseProv["health-check"].GetProperty("enable").GetBoolean());
        Assert.Equal(120, baseProv["health-check"].GetProperty("interval").GetInt32());
        Assert.True(merged.ClashProxyProviders.ContainsKey("global-prov"));

        var built = CoreConfigBuilder.Build(merged, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { Language = "en", UseProfileDns = true, BlockQuic = false },
            HasGeoData = false,
            ProfileMergeOverlay = overlay
        });

        using var doc = CoreConfigBuilder.ParseRestrictedYamlToJsonDoc(
            built.Yaml, isEn: true, "built config", "built config", allowEmptyDocument: false);
        Assert.NotNull(doc);

        // Hosts: profile > global > base
        var hosts = doc.RootElement.GetProperty("hosts");
        Assert.Equal("10.0.0.1", hosts.GetProperty("base.internal").GetString());
        Assert.Equal("10.0.2.2", hosts.GetProperty("shared.internal").GetString());
        Assert.Equal("10.0.1.3", hosts.GetProperty("global.internal").GetString());
        Assert.Equal(2, hosts.GetProperty("profile.internal").GetArrayLength());

        // DNS: partial override preserves base enable/enhanced-mode, profile overrides global nameserver & corp policy, preserves global policy
        var dns = doc.RootElement.GetProperty("dns");
        Assert.True(dns.GetProperty("enable").GetBoolean());
        Assert.Equal("https://1.1.1.1/dns-query", dns.GetProperty("nameserver")[0].GetString());
        var policy = dns.GetProperty("nameserver-policy");
        Assert.Equal("10.0.0.99", policy.GetProperty("+.corp.internal").GetString());
        Assert.Equal("10.0.0.54", policy.GetProperty("+.global.internal").GetString());
        Assert.Equal("8.8.8.8", policy.GetProperty("+.profile.internal").GetString());

        // Sniffer: profile overrides override-destination, preserves global TLS ports and base HTTP sniff
        var sniffer = doc.RootElement.GetProperty("sniffer");
        Assert.True(sniffer.GetProperty("enable").GetBoolean());
        Assert.True(sniffer.GetProperty("override-destination").GetBoolean());
        var tlsPorts = sniffer.GetProperty("sniff").GetProperty("TLS").GetProperty("ports");
        Assert.Equal(3, tlsPorts.GetArrayLength());
        Assert.Equal(9443, tlsPorts[2].GetInt32());
        Assert.True(sniffer.GetProperty("sniff").TryGetProperty("HTTP", out _));
    }

    [Theory]
    [InlineData("external-ui: /tmp/ui")]
    [InlineData("external-ui-url: https://evil.example/ui.zip")]
    [InlineData("listeners:\n  - name: bad\n    type: mixed\n    port: 9999")]
    [InlineData("geox-url:\n  geoip: https://evil.example/geoip.dat")]
    [InlineData("external-controller: 0.0.0.0:9090")]
    [InlineData("external-controller-tls: 127.0.0.1:9443")]
    [InlineData("base: &a\n  x: 1\nchild:\n  <<: *a")]
    [InlineData("__proto__:\n  polluted: true")]
    [InlineData("prototype:\n  polluted: true")]
    [InlineData("constructor:\n  polluted: true")]
    [InlineData("prepend-rules:\n  - [unclosed")]
    public void ValidateProfileMergeYaml_RejectsSecurityViolationsAndSyntaxErrors(string invalidYaml)
    {
        Assert.Throws<InvalidDataException>(() => CoreConfigBuilder.ParseAndValidateProfileMergeYaml(invalidYaml, isEn: true));
    }

    [Fact]
    public void ValidateProfileMergeYaml_Enforces512KbLimit_AndAllowsLoopbackAndCommentTemplates()
    {
        var oversized = "hosts:\n  a.test: " + new string('x', CoreConfigBuilder.MaxMainConfigYamlChars + 10);
        Assert.Throws<InvalidDataException>(() => CoreConfigBuilder.ParseAndValidateProfileMergeYaml(oversized, isEn: true));

        foreach (var loopbackYaml in new[]
        {
            "external-controller: 127.0.0.1:9090",
            "external-controller: localhost:9090",
            "external-controller: '[::1]:9090'"
        })
        {
            var (normalized, doc) = CoreConfigBuilder.ParseAndValidateProfileMergeYaml(loopbackYaml, isEn: true);
            using (doc) Assert.NotNull(normalized);
        }

        // Templates are comment-only and normalize to null (no override)
        foreach (var (emptyYaml, isEn) in new[]
        {
            (CoreConfigBuilder.BuildProfileOverrideTemplate(true, false), true),
            (CoreConfigBuilder.BuildProfileOverrideTemplate(false, true), false),
            ("   \n# comment only\n", true)
        })
        {
            var (normalized, doc) = CoreConfigBuilder.ParseAndValidateProfileMergeYaml(emptyYaml, isEn);
            using (doc) Assert.Null(normalized);
        }
    }

    [Fact]
    public void ApplyProfileMergeLayers_StrictValidation_RejectsMissingProxyGroupAndRuleProviderReferences()
    {
        var baseProfile = BuildBaseProfile();

        var missingGroupRule = """
            prepend-rules:
              - DOMAIN-SUFFIX,example.com,NonExistentGroup
            """;
        var ex1 = Assert.Throws<InvalidDataException>(() => CoreConfigBuilder.ApplyProfileMergeLayers(
            baseProfile, null, missingGroupRule, isEn: true, strictReferenceValidation: true));
        Assert.Contains("NonExistentGroup", ex1.Message, StringComparison.Ordinal);

        var missingRuleProvider = """
            prepend-rules:
              - RULE-SET,missing-provider,PROXY
            """;
        var ex2 = Assert.Throws<InvalidDataException>(() => CoreConfigBuilder.ApplyProfileMergeLayers(
            baseProfile, null, missingRuleProvider, isEn: true, strictReferenceValidation: true));
        Assert.Contains("missing-provider", ex2.Message, StringComparison.Ordinal);

        var missingGroupMember = """
            prepend-proxy-groups:
              - name: BrokenGroup
                type: select
                proxies:
                  - MissingNode
            """;
        var ex3 = Assert.Throws<InvalidDataException>(() => CoreConfigBuilder.ApplyProfileMergeLayers(
            baseProfile, null, missingGroupMember, isEn: true, strictReferenceValidation: true));
        Assert.Contains("MissingNode", ex3.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfigInputSnapshot_ChangesFingerprint_WhenGlobalOrProfileOverrideChanges()
    {
        var s1 = new AppSettings { GlobalProfileMergeYaml = null };
        var s2 = new AppSettings { GlobalProfileMergeYaml = "prepend-rules:\n  - DOMAIN-SUFFIX,a.com,PROXY" };

        var snapBase = ConfigInputSnapshot.Create("sub-1", "hash-1", null, 1, 1, null, s1, "Auto", null, profileOverrideYaml: null);
        var snapGlobal = ConfigInputSnapshot.Create("sub-1", "hash-1", null, 1, 1, null, s2, "Auto", null, profileOverrideYaml: null);
        var snapProfile = ConfigInputSnapshot.Create("sub-1", "hash-1", null, 1, 1, null, s1, "Auto", null,
            profileOverrideYaml: "prepend-rules:\n  - DOMAIN-SUFFIX,b.com,DIRECT");

        Assert.NotEqual(snapBase.Fingerprint, snapGlobal.Fingerprint);
        Assert.NotEqual(snapBase.Fingerprint, snapProfile.Fingerprint);
        Assert.NotEqual(snapGlobal.Fingerprint, snapProfile.Fingerprint);

        // WithMutatedFields preserves ProfileOverrideHash
        var mutated = snapProfile.WithMutatedFields(selectedNode: "Smart");
        Assert.Equal(snapProfile.ProfileOverrideHash, mutated.ProfileOverrideHash);
        Assert.NotEmpty(mutated.ProfileOverrideHash);
    }

    [Fact]
    public async Task RefreshSubscriptionAsync_PreservesProfileOverrideYaml_AndBuildsMergedConfig()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new AppStore(dir);
            var sub = BuildBaseProfile();
            const string overrideYaml = """
                prepend-rules:
                  - DOMAIN-SUFFIX,persisted.example.com,My-Custom-Group
                prepend-proxy-groups:
                  - name: My-Custom-Group
                    type: select
                    proxies:
                      - Auto
                      - DIRECT
                dns:
                  nameserver:
                    - https://1.1.1.1/dns-query
                """;
            sub.OverrideYaml = overrideYaml;
            store.SaveSubscription(sub, makeActiveIfNone: true);

            const string refreshedYaml = """
                proxies:
                  - name: Fresh-SG
                    type: ss
                    server: 9.9.9.9
                    port: 443
                    cipher: aes-128-gcm
                    password: fresh-password
                rules:
                  - MATCH,PROXY
                """;
            var fetchedParsed = SubscriptionService.ParseContent(refreshedYaml);

            using var core = new CoreManager(store, dir);
            using var ops = new OperationCoordinator();
            using var api = new ClashApiClient();
            using var sysProxy = new SystemProxyService(store, new TestFixtures.NoOpSystemProxyBackend());
            var conns = new ConnectionSnapshotService(api);
            var history = new ProfileHistoryStore(dir);
            var journal = new TransactionJournal(dir);
            var recovery = new RecoveryCoordinator(journal);
            var tracker = new ConfigApplyTracker(ConfigApplyTracker.CaptureInitialDesiredSnapshot(store));
            var runtime = new RuntimeService(core, api, sysProxy, conns, ops, tracker, null, store);
            var activation = new ProfileActivationService(store, core, journal, recovery, runtime, tracker);
            var nodeService = new SubscriptionNodeService(store, history, journal, recovery, runtime, tracker,
                new SubscriptionNodeServiceHooks
                {
                    FetchSubscriptionAsync = (_, _, _, _) => Task.FromResult(
                        new FetchedSubscriptionResult { Parsed = fetchedParsed, Raw = refreshedYaml })
                }, core, activation);

            var summary = await nodeService.RefreshSubscriptionAsync(sub.Id);
            Assert.Equal(1, summary.NodesAfter);

            // Verify OverrideYaml survived refresh and remote nodes updated
            var updated = store.GetSubscription(sub.Id, includeRaw: true);
            Assert.NotNull(updated);
            Assert.Equal(overrideYaml.Trim(), updated.OverrideYaml);
            Assert.Single(updated.Nodes);
            Assert.Equal("Fresh-SG", updated.Nodes[0].Name);
            Assert.Equal(refreshedYaml, updated.Raw);

            // Verify BuildConfigCore layers override on top of refreshed subscription
            var built = activation.BuildConfigCore(updated, store.GetSettings(), "Auto", [], []);
            Assert.Contains("DOMAIN-SUFFIX,persisted.example.com,My-Custom-Group", built.Rules);
            Assert.Contains("name: My-Custom-Group", built.Yaml, StringComparison.Ordinal);
            Assert.Contains("name: Fresh-SG", built.Yaml, StringComparison.Ordinal);
            Assert.Contains("https://1.1.1.1/dns-query", built.Yaml, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task RefreshSubscriptionAsync_WhenApplyFails_RollsBackSubscriptionAndPreservesOverrideYaml()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new AppStore(dir);
            var sub = BuildBaseProfile();
            const string overrideYaml = """
                prepend-rules:
                  - DOMAIN-SUFFIX,custom.example.com,Base-Group
                """;
            sub.OverrideYaml = overrideYaml;
            store.SaveSubscription(sub, makeActiveIfNone: true);

            const string brokenRefreshYaml = """
                proxies:
                  - name: Only-New-Node
                    type: ss
                    server: 9.9.9.9
                    port: 443
                    cipher: aes-128-gcm
                    password: fresh-password
                rules:
                  - MATCH,PROXY
                """;
            var fetchedParsed = SubscriptionService.ParseContent(brokenRefreshYaml);

            using var core = new CoreManager(store, dir);
            using var ops = new OperationCoordinator();
            using var api = new ClashApiClient();
            using var sysProxy = new SystemProxyService(store, new TestFixtures.NoOpSystemProxyBackend());
            var conns = new ConnectionSnapshotService(api);
            var history = new ProfileHistoryStore(dir);
            var journal = new TransactionJournal(dir);
            var recovery = new RecoveryCoordinator(journal);
            var tracker = new ConfigApplyTracker(ConfigApplyTracker.CaptureInitialDesiredSnapshot(store));
            var runtime = new RuntimeService(core, api, sysProxy, conns, ops, tracker, null, store);
            runtime.CoreIntended = true;
            var activation = new ProfileActivationService(store, core, journal, recovery, runtime, tracker);
            var nodeService = new SubscriptionNodeService(store, history, journal, recovery, runtime, tracker,
                new SubscriptionNodeServiceHooks
                {
                    FetchSubscriptionAsync = (_, _, _, _) => Task.FromResult(
                        new FetchedSubscriptionResult { Parsed = fetchedParsed, Raw = brokenRefreshYaml }),
                    RestartCoreIfRunningAsync = _ => throw new InvalidDataException("Simulated core validation failure after refresh"),
                    StartCoreAsync = _ => Task.CompletedTask
                }, core, activation);

            await Assert.ThrowsAsync<InvalidDataException>(() => nodeService.RefreshSubscriptionAsync(sub.Id));

            // Store must have rolled back to original Base-US/Base-JP nodes and preserved OverrideYaml
            var restored = store.GetSubscription(sub.Id, includeRaw: true);
            Assert.NotNull(restored);
            Assert.Equal(["Base-US", "Base-JP"], restored.Nodes.Select(static n => n.Name).ToArray());
            Assert.Equal(overrideYaml.Trim(), restored.OverrideYaml);
            Assert.Equal(RuntimeConsistencyState.RolledBack, tracker.CaptureSnapshot(
                ConfigApplyTracker.CaptureInitialDesiredSnapshot(store), isCoreRunning: false).State);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task DartController_SaveProfileOverrideAndGlobalMerge_RejectsInvalidWithoutSaving_AndPersistsValid()
    {
        var dir = CreateTempDir();
        try
        {
            using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(dir, "no-bin"), proxyBackend: new TestFixtures.NoOpSystemProxyBackend());
            var sub = BuildBaseProfile();
            ctrl.Store.SaveSubscription(sub, makeActiveIfNone: true);

            // Invalid per-profile override (missing group reference) fails without saving
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ctrl.SaveProfileOverrideYamlAsync(sub.Id, "prepend-rules:\n  - DOMAIN-SUFFIX,bad.test,DoesNotExist"));
            Assert.Null(ctrl.Store.GetSubscriptionMetadata(sub.Id)?.OverrideYaml);

            // Invalid global merge (prohibited key) fails without saving
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ctrl.SaveGlobalProfileMergeYamlAsync("external-ui: /bad/path"));
            Assert.Null(ctrl.Store.GetSettings().GlobalProfileMergeYaml);

            // Valid global + per-profile overrides save cleanly and preserve raw subscription
            const string globalYaml = "hosts:\n  shared.internal: 10.10.0.1";
            const string profileYaml = "hosts:\n  shared.internal: 10.20.0.1\nprepend-rules:\n  - DOMAIN-SUFFIX,ok.test,PROXY";
            await ctrl.SaveGlobalProfileMergeYamlAsync(globalYaml);
            await ctrl.SaveProfileOverrideYamlAsync(sub.Id, profileYaml);

            Assert.Equal(globalYaml, ctrl.Store.GetSettings().GlobalProfileMergeYaml);
            Assert.Equal(profileYaml, ctrl.Store.GetSubscriptionMetadata(sub.Id)?.OverrideYaml);
            Assert.Equal(BaseSubscriptionYaml, ctrl.Store.GetSubscriptionNameAndRaw(sub.Id)?.Raw);

            // Built config reflects both layers with profile precedence
            var (_, built) = await ctrl.BuildCurrentConfigInternalAsync();
            Assert.Contains($"DOMAIN-SUFFIX,ok.test,{AppConstants.ProxyGroup}", built.Rules);
            using (var builtDoc = CoreConfigBuilder.ParseRestrictedYamlToJsonDoc(built.Yaml, true, "built", "built", false))
            {
                Assert.NotNull(builtDoc);
                Assert.Equal("10.20.0.1", builtDoc.RootElement.GetProperty("hosts").GetProperty("shared.internal").GetString());
            }

            // Clearing override via comment-only YAML succeeds
            await ctrl.SaveProfileOverrideYamlAsync(sub.Id, CoreConfigBuilder.BuildProfileOverrideTemplate(true, false));
            Assert.Null(ctrl.Store.GetSubscriptionMetadata(sub.Id)?.OverrideYaml);
            await ctrl.ResetGlobalProfileMergeYamlAsync();
            Assert.Null(ctrl.Store.GetSettings().GlobalProfileMergeYaml);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void MainConfigYaml_RemainsBackwardCompatible_AndComposesWithProfileMerge()
    {
        var baseProfile = BuildBaseProfile();
        var settings = new AppSettings
        {
            Language = "en",
            BlockQuic = false,
            MainConfigYaml = """
                mixed-port: 7890
                mode: rule
                log-level: info
                hosts:
                  main.internal: 192.168.1.10
                  shared.internal: 192.168.1.20
                prepend-rules:
                  - DOMAIN-SUFFIX,main.example.com,PROXY
                """,
            GlobalProfileMergeYaml = """
                hosts:
                  shared.internal: 192.168.2.20
                prepend-rules:
                  - DOMAIN-SUFFIX,global.example.com,DIRECT
                """
        };

        var (merged, overlay) = CoreConfigBuilder.ApplyProfileMergeLayers(
            baseProfile, settings.GlobalProfileMergeYaml, baseProfile.OverrideYaml, isEn: true);
        var built = CoreConfigBuilder.Build(merged, new CoreConfigBuildOptions
        {
            Settings = settings,
            HasGeoData = false,
            ProfileMergeOverlay = overlay
        });

        Assert.Contains($"DOMAIN-SUFFIX,main.example.com,{AppConstants.ProxyGroup}", built.Rules);
        Assert.Contains("DOMAIN-SUFFIX,global.example.com,DIRECT", built.Rules);
        using var builtDoc = CoreConfigBuilder.ParseRestrictedYamlToJsonDoc(built.Yaml, true, "built", "built", false);
        Assert.NotNull(builtDoc);
        var hosts = builtDoc.RootElement.GetProperty("hosts");
        Assert.Equal("192.168.1.10", hosts.GetProperty("main.internal").GetString());
        Assert.Equal("192.168.2.20", hosts.GetProperty("shared.internal").GetString());
    }

    [Fact]
    public async Task SaveOverridesAndBuild_ParseSavedYamlOnce_AndPerformZeroYamlReparsesForDnsAndSniffer()
    {
        var dir = CreateTempDir();
        try
        {
            using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(dir, "no-bin"), proxyBackend: new TestFixtures.NoOpSystemProxyBackend());
            var parses = new List<string>();
            CoreConfigBuilder.RestrictedYamlParseObserverForTest = ctx => parses.Add(ctx);
            try
            {
                const string globalYaml = """
                    prepend-rules:
                      - DOMAIN-SUFFIX,global-once.example.com,PROXY
                    dns:
                      nameserver:
                        - https://dns.alidns.com/dns-query
                    sniffer:
                      override-destination: false
                    """;

                // 1. Save global override when no active profile is selected -> exactly 1 parse
                parses.Clear();
                await ctrl.SaveGlobalProfileMergeYamlAsync(globalYaml);
                Assert.Single(parses);

                // 2. Add active profile and save global override again -> exactly 1 parse (no profile override yet)
                var sub = BuildBaseProfile();
                ctrl.Store.SaveSubscription(sub, makeActiveIfNone: true);
                parses.Clear();
                await ctrl.SaveGlobalProfileMergeYamlAsync(globalYaml);
                Assert.Single(parses);

                // 3. Save per-profile override while global override is also set -> 1 parse for profile + 1 for global (0 for dns/sniffer)
                const string profileYaml = """
                    prepend-rules:
                      - DOMAIN-SUFFIX,profile-once.example.com,Base-Group
                    dns:
                      nameserver-policy:
                        "+.corp.internal": 10.0.0.53
                    sniffer:
                      override-destination: true
                    """;
                parses.Clear();
                await ctrl.SaveProfileOverrideYamlAsync(sub.Id, profileYaml);
                Assert.Equal(2, parses.Count);
                Assert.DoesNotContain(parses, static c => c is "dns" or "sniffer");

                // 4. Clear global override and save per-profile override -> exactly 1 parse
                await ctrl.ResetGlobalProfileMergeYamlAsync();
                parses.Clear();
                await ctrl.SaveProfileOverrideYamlAsync(sub.Id, profileYaml);
                Assert.Single(parses);

                // 5. CoreConfigBuilder.Build with dns + sniffer overlay performs 0 YAML parses
                var (merged, overlay) = CoreConfigBuilder.ApplyProfileMergeLayers(sub, globalYaml, profileYaml, isEn: true);
                parses.Clear();
                var built = CoreConfigBuilder.Build(merged, new CoreConfigBuildOptions
                {
                    Settings = new AppSettings { Language = "en", EnableTun = true, TunDnsMode = "fake-ip", UseProfileDns = true, BlockQuic = false },
                    HasGeoData = true,
                    ProfileMergeOverlay = overlay
                });
                Assert.Empty(parses);
                Assert.Contains("https://dns.alidns.com/dns-query", built.Yaml, StringComparison.Ordinal);
                Assert.Contains("+.corp.internal", built.Yaml, StringComparison.Ordinal);
            }
            finally
            {
                CoreConfigBuilder.RestrictedYamlParseObserverForTest = null;
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ApplyProfileMergeLayers_CopyOnWrite_SharesUnmodifiedCollections_AndIsolatesAllDirectives()
    {
        var baseProfile = BuildBaseProfile();

        // 1. Metadata-only (dns + sniffer) override shares all 6 profile collections without cloning
        const string overlayOnlyYaml = """
            dns:
              nameserver:
                - https://1.1.1.1/dns-query
            sniffer:
              override-destination: false
            """;
        var (cowMerged, cowOverlay) = CoreConfigBuilder.ApplyProfileMergeLayers(
            baseProfile, overlayOnlyYaml, null, isEn: true, strictReferenceValidation: true);
        Assert.NotNull(cowOverlay);
        Assert.Same(baseProfile.Nodes, cowMerged.Nodes);
        Assert.Same(baseProfile.PolicyGroups, cowMerged.PolicyGroups);
        Assert.Same(baseProfile.ClashRules, cowMerged.ClashRules);
        Assert.Same(baseProfile.ClashRuleProviders, cowMerged.ClashRuleProviders);
        Assert.Same(baseProfile.ClashProxyProviders, cowMerged.ClashProxyProviders);
        Assert.Same(baseProfile.ClashHosts, cowMerged.ClashHosts);

        // 2. Full-directive override mutates every section without touching baseProfile or its elements
        var origNodeNames = baseProfile.Nodes.Select(static n => n.Name).ToArray();
        var origGroupNames = baseProfile.PolicyGroups.Select(static g => g.Name).ToArray();
        var origRules = baseProfile.ClashRules.ToArray();
        var origRuleProvInterval = baseProfile.ClashRuleProviders["base-rules"].Interval;
        var origProxyProvInterval = baseProfile.ClashProxyProviders["base-prov"]["interval"].GetInt32();
        var origProxyProvHcInterval = baseProfile.ClashProxyProviders["base-prov"]["health-check"].GetProperty("interval").GetInt32();
        var origSharedHost = baseProfile.ClashHosts["shared.internal"].ToArray();

        const string allDirectivesGlobal = """
            prepend-proxies:
              - name: Pre-Node
                type: socks5
                server: 127.0.0.1
                port: 1081
            append-proxies:
              - name: App-Node
                type: socks5
                server: 127.0.0.1
                port: 1082
            proxy-providers:
              base-prov:
                interval: 1200
                health-check:
                  interval: 120
              added-prov:
                type: http
                url: https://example.com/added-prov.yaml
                interval: 3600
            prepend-proxy-groups:
              - name: Pre-Group
                type: select
                proxies:
                  - Pre-Node
            append-proxy-groups:
              - name: App-Group
                type: select
                proxies:
                  - App-Node
            rule-providers:
              base-rules:
                interval: 600
              added-rules:
                type: http
                behavior: domain
                url: https://example.com/added-rules.yaml
                interval: 3600
            prepend-rules:
              - DOMAIN-SUFFIX,pre.test,Pre-Group
            append-rules:
              - DOMAIN-SUFFIX,app.test,App-Group
            hosts:
              shared.internal: 10.99.0.1
              added.internal: 10.99.0.2
            """;

        const string replaceProfile = """
            proxies:
              - name: Replaced-Node
                type: socks5
                server: 127.0.0.1
                port: 1089
            proxy-groups:
              - name: Replaced-Group
                type: select
                proxies:
                  - Replaced-Node
            rules:
              - DOMAIN-SUFFIX,replaced.test,Replaced-Group
              - MATCH,PROXY
            """;

        var (appendMerged, _) = CoreConfigBuilder.ApplyProfileMergeLayers(
            baseProfile, allDirectivesGlobal, null, isEn: true, strictReferenceValidation: true);

        // Merged reflects prepend/append & map merges
        Assert.Equal(["Pre-Node", "Base-US", "Base-JP", "App-Node"], appendMerged.Nodes.Select(static n => n.Name).ToArray());
        Assert.Equal(["Pre-Group", "Base-Group", "App-Group"], appendMerged.PolicyGroups.Select(static g => g.Name).ToArray());
        Assert.Equal(600, appendMerged.ClashRuleProviders["base-rules"].Interval);
        Assert.Equal(1200, appendMerged.ClashProxyProviders["base-prov"]["interval"].GetInt32());
        Assert.Equal(["10.99.0.1"], appendMerged.ClashHosts["shared.internal"]);

        var (replaceMerged, _) = CoreConfigBuilder.ApplyProfileMergeLayers(
            baseProfile, null, replaceProfile, isEn: true, strictReferenceValidation: true);
        Assert.Equal(["Replaced-Node"], replaceMerged.Nodes.Select(static n => n.Name).ToArray());
        Assert.Equal(["Replaced-Group"], replaceMerged.PolicyGroups.Select(static g => g.Name).ToArray());
        Assert.Equal(["DOMAIN-SUFFIX,replaced.test,Replaced-Group", "MATCH,PROXY"], replaceMerged.ClashRules);

        // Base profile and every element must remain completely untouched
        Assert.Equal(origNodeNames, baseProfile.Nodes.Select(static n => n.Name).ToArray());
        Assert.Equal(origGroupNames, baseProfile.PolicyGroups.Select(static g => g.Name).ToArray());
        Assert.Equal(origRules, baseProfile.ClashRules.ToArray());
        Assert.Single(baseProfile.ClashRuleProviders);
        Assert.Equal(origRuleProvInterval, baseProfile.ClashRuleProviders["base-rules"].Interval);
        Assert.Single(baseProfile.ClashProxyProviders);
        Assert.Equal(origProxyProvInterval, baseProfile.ClashProxyProviders["base-prov"]["interval"].GetInt32());
        Assert.Equal(origProxyProvHcInterval, baseProfile.ClashProxyProviders["base-prov"]["health-check"].GetProperty("interval").GetInt32());
        Assert.Equal(2, baseProfile.ClashHosts.Count);
        Assert.Equal(origSharedHost, baseProfile.ClashHosts["shared.internal"].ToArray());
    }

    [Fact]
    public void EmitMergedDnsAndSniffer_DirectJsonEmission_PreservesDefaultAndCustomCombinations()
    {
        var baseProfile = BuildBaseProfile();
        baseProfile.ClashDns = new ProfileDnsConfig
        {
            Nameserver = ["223.5.5.5", "10.0.0.53"],
            DefaultNameserver = ["223.5.5.5"],
            FakeIpFilter = ["+.corp.local"],
            NameserverPolicy = new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                ["+.internal.corp"] = ["10.0.0.53"]
            }
        };

        const string overlayYaml = """
            dns:
              nameserver-policy:
                "+.override.internal": 10.0.0.99
            sniffer:
              override-destination: false
              sniff:
                TLS:
                  ports:
                    - 443
                    - 8443
                    - 9443
            """;

        var (merged, overlay) = CoreConfigBuilder.ApplyProfileMergeLayers(baseProfile, overlayYaml, null, isEn: true);
        Assert.NotNull(overlay);

        var scenarios = new (string Name, AppSettings Settings, bool HasGeoData, string ExpectedEnhancedMode, bool ExpectFakeIpRange6, bool ExpectCustomBypass, bool ExpectFallbackFilter)[]
        {
            ("default_no_tun", new AppSettings { Language = "en", EnableTun = false, BlockQuic = false }, true, "redir-host", false, false, true),
            ("tun_fakeip_ipv6", new AppSettings { Language = "en", EnableTun = true, TunDnsMode = "fake-ip", EnableIpv6 = true, BlockQuic = false }, true, "fake-ip", true, false, true),
            ("tun_redirhost_nogeo", new AppSettings { Language = "en", EnableTun = true, TunDnsMode = "redir-host", EnableIpv6 = false, BlockQuic = false }, false, "redir-host", false, false, true),
            ("tun_custom_bypass", new AppSettings { Language = "en", EnableTun = true, TunDnsMode = "fake-ip", TunBypassLan = false, TunBypassDomains = ["corp.test"], TunBypassCidrs = ["198.51.100.0/24"], BlockQuic = false }, true, "fake-ip", false, true, true),
            ("profile_dns_enabled", new AppSettings { Language = "en", EnableTun = true, TunDnsMode = "fake-ip", UseProfileDns = true, EnableDnsOverride = false, BlockQuic = false }, true, "fake-ip", false, false, true),
            ("dns_override_enabled", new AppSettings { Language = "en", EnableTun = false, EnableDnsOverride = true, BlockQuic = false }, true, "redir-host", false, false, false)
        };

        foreach (var sc in scenarios)
        {
            var parseCount = 0;
            CoreConfigBuilder.RestrictedYamlParseObserverForTest = _ => parseCount++;
            BuiltCoreConfig built;
            try
            {
                built = CoreConfigBuilder.Build(merged, new CoreConfigBuildOptions
                {
                    Settings = sc.Settings,
                    HasGeoData = sc.HasGeoData,
                    ProfileMergeOverlay = overlay
                });
            }
            finally
            {
                CoreConfigBuilder.RestrictedYamlParseObserverForTest = null;
            }

            Assert.Equal(0, parseCount);

            using var doc = CoreConfigBuilder.ParseRestrictedYamlToJsonDoc(
                built.Yaml, isEn: true, sc.Name, sc.Name, allowEmptyDocument: false);
            Assert.NotNull(doc);

            var dns = doc.RootElement.GetProperty("dns");
            Assert.True(dns.GetProperty("enable").GetBoolean());
            Assert.Equal(sc.ExpectedEnhancedMode, dns.GetProperty("enhanced-mode").GetString());
            Assert.Equal(sc.ExpectFakeIpRange6, dns.TryGetProperty("fake-ip-range6", out _));
            Assert.Equal(sc.ExpectFallbackFilter, dns.TryGetProperty("fallback-filter", out _));
            Assert.Equal("10.0.0.99", dns.GetProperty("nameserver-policy").GetProperty("+.override.internal").GetString());

            var sniffer = doc.RootElement.GetProperty("sniffer");
            Assert.True(sniffer.GetProperty("enable").GetBoolean());
            Assert.False(sniffer.GetProperty("override-destination").GetBoolean());
            Assert.Equal(9443, sniffer.GetProperty("sniff").GetProperty("TLS").GetProperty("ports")[2].GetInt32());
            Assert.True(sniffer.GetProperty("sniff").TryGetProperty("HTTP", out _));

            var skipDoms = sniffer.GetProperty("skip-domain").EnumerateArray().Select(static e => e.GetString()).ToList();
            var skipCidrs = sniffer.GetProperty("skip-dst-address").EnumerateArray().Select(static e => e.GetString()).ToList();
            if (sc.ExpectCustomBypass)
            {
                Assert.Contains("+.corp.test", skipDoms);
                Assert.Contains("198.51.100.0/24", skipCidrs);
                Assert.DoesNotContain("10.0.0.0/8", skipCidrs);
            }
            else
            {
                Assert.Contains("10.0.0.0/8", skipCidrs);
            }
        }
    }

    [Fact]
    public void ApplyProfileMergeLayers_LargeSubscription_UsesCopyOnWriteAndPreParsedDocumentWithoutExtraParses()
    {
        const int nodeCount = 1000;
        const int ruleCount = 10000;
        var nodes = new List<ProxyNode>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            nodes.Add(new ProxyNode
            {
                Name = $"Large-Node-{i:D4}",
                Type = "ss",
                Server = $"node{i}.example.com",
                Port = 443,
                Cipher = "aes-128-gcm",
                Password = $"pwd-{i}"
            });
        }
        var rules = new List<string>(ruleCount + 1);
        for (var i = 0; i < ruleCount; i++)
        {
            rules.Add($"DOMAIN-SUFFIX,large{i}.example.com,PROXY");
        }
        rules.Add("MATCH,PROXY");
        var large = new HydratedSubscription
        {
            Id = "large-cow-sub",
            Name = "Large COW Profile",
            Format = "clash",
            Nodes = nodes,
            PolicyGroups = [new PolicyGroup { Name = "Large-Group", Type = "select", Members = ["Large-Node-0000"] }],
            ClashRules = rules
        };

        const string overrideYaml = """
            dns:
              nameserver:
                - https://1.1.1.1/dns-query
            sniffer:
              override-destination: false
            """;

        var (normalized, preParsedDoc) = CoreConfigBuilder.ParseAndValidateProfileMergeYaml(overrideYaml, isEn: true);
        using (preParsedDoc)
        {
            Assert.NotNull(normalized);
            Assert.NotNull(preParsedDoc);

            var parseCount = 0;
            CoreConfigBuilder.RestrictedYamlParseObserverForTest = _ => parseCount++;
            try
            {
                // Warmup JIT
                _ = CoreConfigBuilder.ApplyProfileMergeLayers(
                    large, normalized, null, isEn: true, strictReferenceValidation: true, preParsedGlobalDoc: preParsedDoc);

                parseCount = 0;
                var allocBeforeCow = GC.GetAllocatedBytesForCurrentThread();
                var (merged, overlay) = CoreConfigBuilder.ApplyProfileMergeLayers(
                    large, normalized, null, isEn: true, strictReferenceValidation: true, preParsedGlobalDoc: preParsedDoc);
                var cowAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBeforeCow;

                var allocBeforeClone = GC.GetAllocatedBytesForCurrentThread();
                _ = large.Clone(includeRaw: false);
                var cloneAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBeforeClone;

                Assert.Equal(0, parseCount);
                Assert.NotNull(overlay);
                Assert.Same(large.Nodes, merged.Nodes);
                Assert.Same(large.ClashRules, merged.ClashRules);
                Assert.True(cowAlloc < cloneAlloc / 4,
                    $"Expected COW merge ({cowAlloc} B) to allocate far less than full Clone ({cloneAlloc} B).");
            }
            finally
            {
                CoreConfigBuilder.RestrictedYamlParseObserverForTest = null;
            }
        }
    }

    [Theory]
    [InlineData("prepend-rules: not-a-list", "prepend-rules must be a YAML sequence of rule strings.", "prepend-rules 必须是规则字符串列表。")]
    [InlineData("rules: 123", "rules must be a YAML sequence of rule strings.", "rules 必须是规则字符串列表。")]
    [InlineData("append-rules:\n  a: b", "append-rules must be a YAML sequence of rule strings.", "append-rules 必须是规则字符串列表。")]
    [InlineData("prepend-rules:\n  - ''", "prepend-rules entries must be non-empty strings.", "prepend-rules 中的每一项必须为非空字符串。")]
    [InlineData("rules:\n  - '   '", "rules entries must be non-empty strings.", "rules 中的每一项必须为非空字符串。")]
    [InlineData("append-rules:\n  - 42", "append-rules entries must be non-empty strings.", "append-rules 中的每一项必须为非空字符串。")]
    [InlineData("hosts: not-a-map", "hosts must be a YAML mapping.", "hosts 必须是 YAML 键值映射。")]
    [InlineData("hosts:\n  a.local: ''", "hosts entry 'a.local' cannot be empty.", "hosts 项 “a.local” 的值不能为空。")]
    [InlineData("hosts:\n  a.local:\n    - '127.0.0.1'\n    - '   '", "hosts entry 'a.local' must contain only non-empty strings.", "hosts 项 “a.local” 的列表元素必须为非空字符串。")]
    [InlineData("hosts:\n  a.local:\n    - 123", "hosts entry 'a.local' must contain only non-empty strings.", "hosts 项 “a.local” 的列表元素必须为非空字符串。")]
    [InlineData("hosts:\n  a.local: 123", "hosts entry 'a.local' must be a string or string list.", "hosts 项 “a.local” 的值必须为字符串或字符串列表。")]
    [InlineData("dns: not-a-map", "dns must be a YAML mapping.", "dns 必须是 YAML 键值映射。")]
    [InlineData("sniffer:\n  - item", "sniffer must be a YAML mapping.", "sniffer 必须是 YAML 键值映射。")]
    [InlineData("external-controller: 0.0.0.0:9090", "external-controller must bind to a loopback address (127.0.0.1, ::1, or localhost).", "external-controller 仅允许绑定到本地回环地址（127.0.0.1、::1 或 localhost）。")]
    [InlineData("external-controller: 9090", "external-controller must bind to a loopback address (127.0.0.1, ::1, or localhost).", "external-controller 仅允许绑定到本地回环地址（127.0.0.1、::1 或 localhost）。")]
    public void SharedRootValidationHelpers_RejectInvalidYamlConsistentlyAcrossMainConfigAndProfileOverride(
        string invalidYaml, string expectedEn, string expectedZh)
    {
        var mainEn = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ValidateAndApplyMainConfigToSettings(invalidYaml, new AppSettings(), isEn: true));
        Assert.Equal(expectedEn, mainEn.Message);

        var mainZh = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ValidateAndApplyMainConfigToSettings(invalidYaml, new AppSettings(), isEn: false));
        Assert.Equal(expectedZh, mainZh.Message);

        var overrideEn = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ParseAndValidateProfileMergeYaml(invalidYaml, isEn: true));
        Assert.Equal(expectedEn, overrideEn.Message);

        var overrideZh = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ParseAndValidateProfileMergeYaml(invalidYaml, isEn: false));
        Assert.Equal(expectedZh, overrideZh.Message);
    }

    [Fact]
    public void SharedRootValidationHelpers_PreservePathSpecificContextAndSectionRules()
    {
        // Prohibited keys include caller-specific context text in both languages
        var mainProhibitedEn = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ValidateAndApplyMainConfigToSettings("external-ui: ./ui", new AppSettings(), isEn: true));
        Assert.Equal("Prohibited configuration key 'external-ui' is not allowed in main configuration.", mainProhibitedEn.Message);

        var mainProhibitedZh = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ValidateAndApplyMainConfigToSettings("external-ui: ./ui", new AppSettings(), isEn: false));
        Assert.Equal("主配置文件不允许使用受限配置项 “external-ui”。", mainProhibitedZh.Message);

        var overrideProhibitedEn = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ParseAndValidateProfileMergeYaml("external-ui: ./ui", isEn: true));
        Assert.Equal("Prohibited configuration key 'external-ui' is not allowed in override YAML.", overrideProhibitedEn.Message);

        var overrideProhibitedZh = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ParseAndValidateProfileMergeYaml("external-ui: ./ui", isEn: false));
        Assert.Equal("覆写配置不允许使用受限配置项 “external-ui”。", overrideProhibitedZh.Message);

        // Main config rejects non-mapping profile section in both languages; override does not enforce profile mapping
        var mainProfileEn = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ValidateAndApplyMainConfigToSettings("profile: not-a-map", new AppSettings(), isEn: true));
        Assert.Equal("profile must be a YAML mapping.", mainProfileEn.Message);

        var mainProfileZh = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ValidateAndApplyMainConfigToSettings("profile: not-a-map", new AppSettings(), isEn: false));
        Assert.Equal("profile 必须是 YAML 键值映射。", mainProfileZh.Message);

        var (profileNorm, profileDoc) = CoreConfigBuilder.ParseAndValidateProfileMergeYaml("profile: not-a-map", isEn: true);
        using (profileDoc) Assert.NotNull(profileNorm);

        // Main config rejects managed sections; override allows them
        var mainManagedEn = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ValidateAndApplyMainConfigToSettings("proxies: []", new AppSettings(), isEn: true));
        Assert.Equal(
            "Section 'proxies' is managed automatically by Dart. Manage nodes and rules in Node Management or Routing Rules.",
            mainManagedEn.Message);

        var mainManagedZh = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ValidateAndApplyMainConfigToSettings("proxies: []", new AppSettings(), isEn: false));
        Assert.Equal("配置段「proxies」由 Dart 自动管理，请在「节点管理」或「分流规则」页面维护。", mainManagedZh.Message);

        var (proxiesNorm, proxiesDoc) = CoreConfigBuilder.ParseAndValidateProfileMergeYaml("proxies: []", isEn: true);
        using (proxiesDoc) Assert.NotNull(proxiesNorm);
    }

    [Fact]
    public async Task DartController_YamlValidationAndResetHelpers_PreserveCheckOrderAndBilingualErrors()
    {
        var dir = CreateTempDir();
        try
        {
            var binDir = Path.Combine(dir, "fake-bin");
            Directory.CreateDirectory(Path.Combine(binDir, "fletch"));
            File.WriteAllText(Path.Combine(binDir, "fletch", AppConstants.FletchBinaryName), "stub");

            using var ctrl = new DartController(dir, bundledBinDirectory: binDir, proxyBackend: new TestFixtures.NoOpSystemProxyBackend());
            Assert.NotNull(ctrl.Core.ResolveBinaryPath());

            const string validGlobalYaml = """
                hosts:
                  helper-test.internal: 10.10.0.1
                """;
            const string validMainYaml = """
                mixed-port: 17890
                mode: rule
                log-level: info
                """;

            var secretField = typeof(CoreManager).GetField("<ClashApiSecret>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var origSecret = (string)secretField.GetValue(ctrl.Core)!;

            var coreCalls = 0;
            (bool Ok, string Output) coreResult = (false, "core-should-not-run");
            ctrl.Core.ValidateConfigYamlOverrideForTest = (_, _) =>
            {
                coreCalls++;
                return Task.FromResult(coreResult);
            };

            // 1. SaveMainConfigYamlAsync runs safety check BEFORE core validation (EN + ZH)
            secretField.SetValue(ctrl.Core, "");
            ctrl.Store.UpdateSettings(static s => s.Language = "en");
            var mainSafeEn = await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveMainConfigYamlAsync(validMainYaml));
            Assert.StartsWith("Main configuration safety check failed: ", mainSafeEn.Message, StringComparison.Ordinal);
            Assert.Equal(0, coreCalls);

            ctrl.Store.UpdateSettings(static s => s.Language = "zh");
            var mainSafeZh = await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveMainConfigYamlAsync(validMainYaml));
            Assert.StartsWith("主配置安全校验失败：", mainSafeZh.Message, StringComparison.Ordinal);
            Assert.Equal(0, coreCalls);

            // 2. SaveMainConfigYamlAsync core validation bilingual errors on synthetic branch (explicit output + blank fallback)
            secretField.SetValue(ctrl.Core, origSecret);
            coreResult = (false, "  bad main yaml  ");
            ctrl.Store.UpdateSettings(static s => s.Language = "en");
            var mainCoreEn = await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveMainConfigYamlAsync(validMainYaml));
            Assert.Equal("Core configuration validation failed: bad main yaml", mainCoreEn.Message);
            Assert.Equal(1, coreCalls);

            ctrl.Store.UpdateSettings(static s => s.Language = "zh");
            var mainCoreZh = await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveMainConfigYamlAsync(validMainYaml));
            Assert.Equal("内核配置校验失败：bad main yaml", mainCoreZh.Message);
            Assert.Equal(2, coreCalls);

            coreResult = (false, "   ");
            ctrl.Store.UpdateSettings(static s => s.Language = "en");
            var mainCoreFallbackEn = await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveMainConfigYamlAsync(validMainYaml));
            Assert.Equal("Core configuration validation failed: Core rejected configuration.", mainCoreFallbackEn.Message);

            ctrl.Store.UpdateSettings(static s => s.Language = "zh");
            var mainCoreFallbackZh = await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveMainConfigYamlAsync(validMainYaml));
            Assert.Equal("内核配置校验失败：内核拒绝了该配置。", mainCoreFallbackZh.Message);

            // 3. SaveGlobalProfileMergeYamlAsync (synthetic branch) runs core validation BEFORE safety check
            secretField.SetValue(ctrl.Core, "");
            coreCalls = 0;
            coreResult = (false, "core-first-synthetic");
            ctrl.Store.UpdateSettings(static s => s.Language = "en");
            var globalCoreSynEn = await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveGlobalProfileMergeYamlAsync(validGlobalYaml));
            Assert.Equal("Core configuration validation failed: core-first-synthetic", globalCoreSynEn.Message);
            Assert.Equal(1, coreCalls);

            ctrl.Store.UpdateSettings(static s => s.Language = "zh");
            var globalCoreSynZh = await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveGlobalProfileMergeYamlAsync(validGlobalYaml));
            Assert.Equal("内核配置校验失败：core-first-synthetic", globalCoreSynZh.Message);
            Assert.Equal(2, coreCalls);

            coreResult = (true, "");
            ctrl.Store.UpdateSettings(static s => s.Language = "en");
            var globalSafeSynEn = await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveGlobalProfileMergeYamlAsync(validGlobalYaml));
            Assert.StartsWith("Global profile merge safety check failed: ", globalSafeSynEn.Message, StringComparison.Ordinal);
            Assert.Equal(3, coreCalls);

            ctrl.Store.UpdateSettings(static s => s.Language = "zh");
            var globalSafeSynZh = await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveGlobalProfileMergeYamlAsync(validGlobalYaml));
            Assert.StartsWith("全局配置覆写安全校验失败：", globalSafeSynZh.Message, StringComparison.Ordinal);
            Assert.Equal(4, coreCalls);

            // 4. SaveGlobalProfileMergeYamlAsync (active profile branch) runs core validation BEFORE safety check
            var sub = BuildBaseProfile();
            ctrl.Store.SaveSubscription(sub, makeActiveIfNone: true);
            coreCalls = 0;
            coreResult = (false, "core-first-active");
            ctrl.Store.UpdateSettings(static s => s.Language = "en");
            var globalCoreActEn = await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveGlobalProfileMergeYamlAsync(validGlobalYaml));
            Assert.Equal("Core configuration validation failed: core-first-active", globalCoreActEn.Message);
            Assert.Equal(1, coreCalls);

            coreResult = (true, "");
            var globalSafeActEn = await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveGlobalProfileMergeYamlAsync(validGlobalYaml));
            Assert.StartsWith("Global profile merge safety check failed: ", globalSafeActEn.Message, StringComparison.Ordinal);
            Assert.Equal(2, coreCalls);

            // 5. SaveProfileOverrideYamlAsync bilingual safety check errors
            var overrideSafeEn = await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveProfileOverrideYamlAsync(sub.Id, validGlobalYaml));
            Assert.StartsWith("Profile override safety check failed: ", overrideSafeEn.Message, StringComparison.Ordinal);

            ctrl.Store.UpdateSettings(static s => s.Language = "zh");
            var overrideSafeZh = await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveProfileOverrideYamlAsync(sub.Id, validGlobalYaml));
            Assert.StartsWith("配置覆写安全校验失败：", overrideSafeZh.Message, StringComparison.Ordinal);

            // 6. Reset helpers no-op when fields are already blank
            secretField.SetValue(ctrl.Core, origSecret);
            var versionBefore = ctrl.Store.StoreMutationVersion;
            await ctrl.ResetMainConfigYamlAsync();
            await ctrl.ResetGlobalProfileMergeYamlAsync();
            Assert.Equal(versionBefore, ctrl.Store.StoreMutationVersion);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static string BuildLargeOverrideYaml(string tag, int proxyCount = 500, int groupCount = 40, int ruleCount = 4000, int hostCount = 200)
    {
        var sb = new StringBuilder(480 * 1024);
        sb.AppendLine("prepend-proxies:");
        for (var i = 0; i < proxyCount; i++)
        {
            sb.Append("  - name: ").Append(tag).Append("-Proxy-").Append(i).AppendLine();
            sb.AppendLine("    type: ss");
            sb.Append("    server: proxy-").Append(i).Append(".edge.example.com").AppendLine();
            sb.AppendLine("    port: 443");
            sb.AppendLine("    cipher: aes-128-gcm");
            sb.Append("    password: secret-").Append(tag).Append('-').Append(i).AppendLine();
            sb.AppendLine("    udp: true");
            sb.AppendLine("    plugin: obfs");
            sb.AppendLine("    plugin-opts:");
            sb.AppendLine("      mode: tls");
            sb.Append("      host: cdn-").Append(i).Append(".example.com").AppendLine();
        }

        sb.AppendLine("prepend-proxy-groups:");
        for (var i = 0; i < groupCount; i++)
        {
            sb.Append("  - name: ").Append(tag).Append("-Group-").Append(i).AppendLine();
            sb.AppendLine("    type: select");
            sb.AppendLine("    proxies:");
            sb.Append("      - ").Append(tag).Append("-Proxy-").Append(i % proxyCount).AppendLine();
            sb.AppendLine("      - DIRECT");
        }

        sb.AppendLine("prepend-rules:");
        for (var i = 0; i < ruleCount; i++)
        {
            sb.Append("  - DOMAIN-SUFFIX,svc-").Append(i).Append('.').Append(tag).Append(".example.com,")
                .Append(tag).Append("-Group-").Append(i % groupCount).AppendLine();
        }

        sb.AppendLine("hosts:");
        for (var i = 0; i < hostCount; i++)
        {
            sb.Append("  host-").Append(i).Append('.').Append(tag).Append(".internal: 10.20.")
                .Append(i / 256).Append('.').Append(i % 256).AppendLine();
        }

        sb.AppendLine("dns:");
        sb.AppendLine("  enable: true");
        sb.AppendLine("  nameserver:");
        sb.AppendLine("    - https://dns.alidns.com/dns-query");
        sb.AppendLine("    - https://doh.pub/dns-query");
        sb.AppendLine("  nameserver-policy:");
        for (var i = 0; i < 60; i++)
        {
            sb.Append("    '+.dns-").Append(i).Append('.').Append(tag).Append(".internal': 10.0.0.")
                .Append((i % 250) + 1).AppendLine();
        }

        sb.AppendLine("sniffer:");
        sb.AppendLine("  enable: true");
        sb.AppendLine("  override-destination: true");
        sb.AppendLine("  skip-domain:");
        sb.Append("    - '+.").Append(tag).Append(".local'").AppendLine();
        return sb.ToString();
    }

    [Fact]
    public void ApplyProfileMergeLayers_CachesCompiledLayers_ZeroReparsesOnRepeatedBuilds_AndSwitchesProfileWithoutReparsingGlobal()
    {
        var baseProfile = BuildBaseProfile();
        const string globalYaml = """
            prepend-proxies:
              - name: Cache-Global-Node
                type: ss
                server: cache-global.example.com
                port: 443
                cipher: aes-128-gcm
                password: global-cache-secret
            prepend-rules:
              - DOMAIN-SUFFIX,cache-global.example.com,PROXY
            dns:
              nameserver:
                - https://1.1.1.1/dns-query
            """;
        const string profileYamlA = """
            append-proxies:
              - name: Cache-Profile-A-Node
                type: ss
                server: cache-prof-a.example.com
                port: 443
                cipher: aes-128-gcm
                password: prof-a-secret
            append-rules:
              - DOMAIN-SUFFIX,cache-prof-a.example.com,DIRECT
            """;
        const string profileYamlB = """
            append-proxies:
              - name: Cache-Profile-B-Node
                type: ss
                server: cache-prof-b.example.com
                port: 443
                cipher: aes-128-gcm
                password: prof-b-secret
            append-rules:
              - DOMAIN-SUFFIX,cache-prof-b.example.com,DIRECT
            """;

        CoreConfigBuilder.ClearProfileMergeLayerCachesForTest();
        var parses = new List<string>();
        CoreConfigBuilder.RestrictedYamlParseObserverForTest = ctx => parses.Add(ctx);
        try
        {
            // 1. First build (cache miss for both global and profile A) -> 1 parse per layer
            var (firstMerged, firstOverlay) = CoreConfigBuilder.ApplyProfileMergeLayers(
                baseProfile, globalYaml, profileYamlA, isEn: true);
            Assert.Equal(2, parses.Count);
            Assert.NotNull(firstOverlay);
            Assert.Contains(firstMerged.Nodes, static n => n.Name == "Cache-Global-Node");
            Assert.Contains(firstMerged.Nodes, static n => n.Name == "Cache-Profile-A-Node");

            // 2. Repeated build with identical YAML and null pre-parsed docs -> 0 parses
            parses.Clear();
            var (secondMerged, secondOverlay) = CoreConfigBuilder.ApplyProfileMergeLayers(
                baseProfile, globalYaml, profileYamlA, isEn: true);
            Assert.Empty(parses);
            Assert.NotNull(secondOverlay);
            Assert.Equal(firstMerged.Nodes.Select(static n => n.Name), secondMerged.Nodes.Select(static n => n.Name));
            Assert.Equal(firstMerged.ClashRules, secondMerged.ClashRules);
            Assert.Equal(firstOverlay.Dns!.Value.GetRawText(), secondOverlay.Dns!.Value.GetRawText());

            // 3. Switch to profile B while keeping global unchanged -> only profile B parses (1 parse)
            parses.Clear();
            var (switchedMerged, _) = CoreConfigBuilder.ApplyProfileMergeLayers(
                baseProfile, globalYaml, profileYamlB, isEn: true);
            Assert.Single(parses);
            Assert.Contains(switchedMerged.Nodes, static n => n.Name == "Cache-Global-Node");
            Assert.Contains(switchedMerged.Nodes, static n => n.Name == "Cache-Profile-B-Node");

            // 4. Subsequent build for profile B -> 0 parses
            parses.Clear();
            _ = CoreConfigBuilder.ApplyProfileMergeLayers(baseProfile, globalYaml, profileYamlB, isEn: true);
            Assert.Empty(parses);

            // 5. Invalid YAML is never cached and preserves localized English/Chinese validation errors
            const string invalidYaml = "dns: not-a-map";
            var errEn = Assert.Throws<InvalidDataException>(() =>
                CoreConfigBuilder.ApplyProfileMergeLayers(baseProfile, invalidYaml, null, isEn: true));
            Assert.Equal("dns must be a YAML mapping.", errEn.Message);
            var errZh = Assert.Throws<InvalidDataException>(() =>
                CoreConfigBuilder.ApplyProfileMergeLayers(baseProfile, invalidYaml, null, isEn: false));
            Assert.Equal("dns 必须是 YAML 键值映射。", errZh.Message);
        }
        finally
        {
            CoreConfigBuilder.RestrictedYamlParseObserverForTest = null;
        }
    }

    [Fact]
    public void ProfileMergeLayers_HydrateEachOverrideProxyOnce_OnPreParsedAndCacheMissBuilds()
    {
        var baseProfile = BuildBaseProfile();
        const string overrideYaml = """
            prepend-proxies:
              - name: Hydrate-Pre-1
                type: ss
                server: pre1.example.com
                port: 443
                cipher: aes-128-gcm
                password: pwd-1
                plugin: obfs
                plugin-opts:
                  mode: tls
                  host: pre1.cdn.example.com
            append-proxies:
              - name: Hydrate-App-1
                type: ss
                server: app1.example.com
                port: 8443
                cipher: aes-128-gcm
                password: pwd-2
              - name: Hydrate-App-2
                type: ss
                server: app2.example.com
                port: 8443
                cipher: aes-128-gcm
                password: pwd-3
            """;

        var hydratedNames = new List<string>();
        ClashYamlParser.HydrateProxyNodeObserverForTest = name => hydratedNames.Add(name);
        try
        {
            // 1. ParseAndValidateProfileMergeYaml followed by ApplyProfileMergeLayers(preParsedGlobalDoc) -> 1 hydration per proxy
            var (normalized, doc) = CoreConfigBuilder.ParseAndValidateProfileMergeYaml(overrideYaml, isEn: true);
            using (doc)
            {
                Assert.NotNull(normalized);
                Assert.NotNull(doc);
                var (mergedPreParsed, _) = CoreConfigBuilder.ApplyProfileMergeLayers(
                    baseProfile, normalized, null, isEn: true, preParsedGlobalDoc: doc);
                Assert.Equal(3, hydratedNames.Count);
                Assert.Contains(mergedPreParsed.Nodes, static n => n.Name == "Hydrate-Pre-1");
                Assert.Contains(mergedPreParsed.Nodes, static n => n.Name == "Hydrate-App-1");
                Assert.Contains(mergedPreParsed.Nodes, static n => n.Name == "Hydrate-App-2");
            }

            // 2. Cache-miss ApplyProfileMergeLayers -> 1 hydration per proxy (not 2)
            CoreConfigBuilder.ClearProfileMergeLayerCachesForTest();
            hydratedNames.Clear();
            var (mergedMiss, _) = CoreConfigBuilder.ApplyProfileMergeLayers(baseProfile, overrideYaml, null, isEn: true);
            Assert.Equal(3, hydratedNames.Count);
            var preNode = Assert.Single(mergedMiss.Nodes, static n => n.Name == "Hydrate-Pre-1");
            Assert.NotNull(preNode.RawProxy);
            Assert.Equal("pre1.example.com", preNode.RawProxy["server"].GetString());
            Assert.NotNull(preNode.PluginOpts);
            Assert.Equal("tls", preNode.PluginOpts["mode"].GetString());

            // 3. Cache-hit ApplyProfileMergeLayers -> 0 hydrations and detached JsonElements remain readable
            hydratedNames.Clear();
            var (mergedHit, _) = CoreConfigBuilder.ApplyProfileMergeLayers(baseProfile, overrideYaml, null, isEn: true);
            Assert.Empty(hydratedNames);
            var preNodeHit = Assert.Single(mergedHit.Nodes, static n => n.Name == "Hydrate-Pre-1");
            Assert.Equal("pre1.example.com", preNodeHit.RawProxy!["server"].GetString());
            Assert.Equal("tls", preNodeHit.PluginOpts!["mode"].GetString());
        }
        finally
        {
            ClashYamlParser.HydrateProxyNodeObserverForTest = null;
        }
    }

    [Fact]
    public void ApplyProfileMergeLayers_CachedLayer_IsolatesDownstreamMutations()
    {
        var baseProfile = BuildBaseProfile();
        const string globalYaml = """
            prepend-proxies:
              - name: Isolated-Node
                type: vmess
                server: isolated.example.com
                port: 443
                uuid: 11111111-1111-1111-1111-111111111111
                alterId: 0
                cipher: auto
                tls: true
                alpn:
                  - h2
                network: ws
                ws-opts:
                  path: /ws-origin
                  headers:
                    Host: origin.example.com
            prepend-proxy-groups:
              - name: Isolated-Group
                type: select
                proxies:
                  - Isolated-Node
                  - DIRECT
                use:
                  - base-prov
            prepend-rules:
              - DOMAIN-SUFFIX,isolated-pre.example.com,Isolated-Group
            append-rules:
              - DOMAIN-SUFFIX,isolated-app.example.com,DIRECT
            hosts:
              isolated.internal:
                - 10.10.10.1
            dns:
              nameserver:
                - https://1.1.1.1/dns-query
            sniffer:
              override-destination: false
            """;

        CoreConfigBuilder.ClearProfileMergeLayerCachesForTest();
        var (merged1, overlay1) = CoreConfigBuilder.ApplyProfileMergeLayers(baseProfile, globalYaml, null, isEn: true);
        Assert.NotNull(overlay1);

        // Mutate every returned collection, ProxyNode, PolicyGroup, host list, and overlay collection
        var node1 = Assert.Single(merged1.Nodes, static n => n.Name == "Isolated-Node");
        node1.Name = "MUTATED-NODE";
        node1.Server = "mutated.invalid";
        node1.Alpn!.Add("http/1.1");
        node1.WsOpts!.Path = "/mutated";
        node1.WsOpts.Headers!["Host"] = "mutated.invalid";
        node1.RawProxy!["injected"] = JsonDocument.Parse("\"bad\"").RootElement.Clone();
        merged1.Nodes.Clear();

        var grp1 = Assert.Single(merged1.PolicyGroups, static g => g.Name == "Isolated-Group");
        grp1.Name = "MUTATED-GROUP";
        grp1.Members.Add("MUTATED-MEMBER");
        grp1.Providers!.Add("MUTATED-PROVIDER");
        merged1.PolicyGroups.Clear();

        merged1.ClashRules.Add("MATCH,REJECT");
        merged1.ClashRules.Clear();
        merged1.ClashHosts["isolated.internal"].Add("9.9.9.9");
        merged1.ClashHosts["injected.internal"] = ["1.2.3.4"];

        overlay1.Hosts!["isolated.internal"].Add("8.8.8.8");
        overlay1.PrependRules!.Add("MUTATED-PRE");
        overlay1.AppendRules!.Add("MUTATED-APP");
        overlay1.OverrideGroupNames!.Add("MUTATED-OVERRIDE-GRP");

        // Second call served from cache must be completely unaffected
        var parseCount = 0;
        CoreConfigBuilder.RestrictedYamlParseObserverForTest = _ => parseCount++;
        try
        {
            var (merged2, overlay2) = CoreConfigBuilder.ApplyProfileMergeLayers(baseProfile, globalYaml, null, isEn: true);
            Assert.Equal(0, parseCount);
            Assert.NotNull(overlay2);

            var node2 = Assert.Single(merged2.Nodes, static n => n.Name == "Isolated-Node");
            Assert.Equal("isolated.example.com", node2.Server);
            Assert.Equal(["h2"], node2.Alpn);
            Assert.Equal("/ws-origin", node2.WsOpts!.Path);
            Assert.Equal("origin.example.com", node2.WsOpts.Headers!["Host"]);
            Assert.False(node2.RawProxy!.ContainsKey("injected"));

            var grp2 = Assert.Single(merged2.PolicyGroups, static g => g.Name == "Isolated-Group");
            Assert.Equal(["Isolated-Node", "DIRECT"], grp2.Members);
            Assert.Equal(["base-prov"], grp2.Providers);

            Assert.Equal(["DOMAIN-SUFFIX,isolated-pre.example.com,Isolated-Group"], overlay2.PrependRules);
            Assert.Equal(["DOMAIN-SUFFIX,isolated-app.example.com,DIRECT"], overlay2.AppendRules);
            Assert.Equal(["10.10.10.1"], merged2.ClashHosts["isolated.internal"]);
            Assert.False(merged2.ClashHosts.ContainsKey("injected.internal"));
            Assert.Equal(["10.10.10.1"], overlay2.Hosts!["isolated.internal"]);
            Assert.DoesNotContain("MUTATED-OVERRIDE-GRP", overlay2.OverrideGroupNames!);
        }
        finally
        {
            CoreConfigBuilder.RestrictedYamlParseObserverForTest = null;
        }
    }

    [Fact]
    public void ApplyProfileMergeLayers_LargeOverrideYaml_BenchmarkRepeatedBuilds()
    {
        var baseProfile = BuildBaseProfile();
        var globalYaml = BuildLargeOverrideYaml("global-bench", proxyCount: 420, groupCount: 30, ruleCount: 3500, hostCount: 150);
        var profileYaml = BuildLargeOverrideYaml("profile-bench", proxyCount: 420, groupCount: 30, ruleCount: 3500, hostCount: 150);
        Assert.True(globalYaml.Length is > 250_000 and < 512 * 1024, $"globalYaml size={globalYaml.Length}");
        Assert.True(profileYaml.Length is > 250_000 and < 512 * 1024, $"profileYaml size={profileYaml.Length}");

        // Warmup JIT on both cold and warm paths
        CoreConfigBuilder.ClearProfileMergeLayerCachesForTest();
        _ = CoreConfigBuilder.ApplyProfileMergeLayers(baseProfile, globalYaml, profileYaml, isEn: true);
        _ = CoreConfigBuilder.ApplyProfileMergeLayers(baseProfile, globalYaml, profileYaml, isEn: true);

        const int coldIterations = 5;
        const int warmIterations = 10;
        var coldParses = 0;
        var warmParses = 0;
        var warmHydrations = 0;

        CoreConfigBuilder.RestrictedYamlParseObserverForTest = _ => coldParses++;
        long coldAllocBytes;
        double coldElapsedMs;
        try
        {
            var allocBeforeCold = GC.GetAllocatedBytesForCurrentThread();
            var tCold = Stopwatch.GetTimestamp();
            for (var i = 0; i < coldIterations; i++)
            {
                CoreConfigBuilder.ClearProfileMergeLayerCachesForTest();
                var (merged, overlay) = CoreConfigBuilder.ApplyProfileMergeLayers(baseProfile, globalYaml, profileYaml, isEn: true);
                Assert.NotNull(overlay);
                Assert.True(merged.Nodes.Count >= 840);
            }
            coldElapsedMs = Stopwatch.GetElapsedTime(tCold).TotalMilliseconds;
            coldAllocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBeforeCold;
        }
        finally
        {
            CoreConfigBuilder.RestrictedYamlParseObserverForTest = null;
        }

        CoreConfigBuilder.RestrictedYamlParseObserverForTest = _ => warmParses++;
        ClashYamlParser.HydrateProxyNodeObserverForTest = _ => warmHydrations++;
        long warmAllocBytes;
        double warmElapsedMs;
        try
        {
            var allocBeforeWarm = GC.GetAllocatedBytesForCurrentThread();
            var tWarm = Stopwatch.GetTimestamp();
            for (var i = 0; i < warmIterations; i++)
            {
                var (merged, overlay) = CoreConfigBuilder.ApplyProfileMergeLayers(baseProfile, globalYaml, profileYaml, isEn: true);
                Assert.NotNull(overlay);
                Assert.True(merged.Nodes.Count >= 840);
            }
            warmElapsedMs = Stopwatch.GetElapsedTime(tWarm).TotalMilliseconds;
            warmAllocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBeforeWarm;
        }
        finally
        {
            CoreConfigBuilder.RestrictedYamlParseObserverForTest = null;
            ClashYamlParser.HydrateProxyNodeObserverForTest = null;
        }

        var coldMsPerBuild = coldElapsedMs / coldIterations;
        var warmMsPerBuild = warmElapsedMs / warmIterations;
        var coldAllocPerBuild = coldAllocBytes / coldIterations;
        var warmAllocPerBuild = warmAllocBytes / warmIterations;

        output.WriteLine(
            $"Large merge benchmark ({globalYaml.Length + profileYaml.Length:N0} chars total): " +
            $"cold={coldMsPerBuild:F2} ms/build ({coldAllocPerBuild:N0} B/build, {coldParses} parses/{coldIterations} builds), " +
            $"warm={warmMsPerBuild:F2} ms/build ({warmAllocPerBuild:N0} B/build, {warmParses} parses/{warmIterations} builds), " +
            $"speedup={coldMsPerBuild / Math.Max(warmMsPerBuild, 0.001):F1}x, " +
            $"allocReduction={coldAllocPerBuild / (double)Math.Max(warmAllocPerBuild, 1):F1}x");

        Assert.Equal(coldIterations * 2, coldParses);
        Assert.Equal(0, warmParses);
        Assert.Equal(0, warmHydrations);
        Assert.True(warmAllocPerBuild < coldAllocPerBuild / 4,
            $"Expected cached merge ({warmAllocPerBuild:N0} B/build) to allocate far less than uncached ({coldAllocPerBuild:N0} B/build).");
        Assert.True(warmMsPerBuild < coldMsPerBuild / 2,
            $"Expected cached merge ({warmMsPerBuild:F2} ms/build) to be significantly faster than uncached ({coldMsPerBuild:F2} ms/build).");
    }
}
