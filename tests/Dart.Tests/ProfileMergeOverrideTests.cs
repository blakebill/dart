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

public sealed class ProfileMergeOverrideTests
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
        Assert.Throws<InvalidDataException>(() => CoreConfigBuilder.ValidateProfileMergeYaml(invalidYaml, isEn: true));
    }

    [Fact]
    public void ValidateProfileMergeYaml_Enforces512KbLimit_AndAllowsLoopbackAndCommentTemplates()
    {
        var oversized = "hosts:\n  a.test: " + new string('x', CoreConfigBuilder.MaxMainConfigYamlChars + 10);
        Assert.Throws<InvalidDataException>(() => CoreConfigBuilder.ValidateProfileMergeYaml(oversized, isEn: true));

        Assert.NotNull(CoreConfigBuilder.ValidateProfileMergeYaml("external-controller: 127.0.0.1:9090", isEn: true));
        Assert.NotNull(CoreConfigBuilder.ValidateProfileMergeYaml("external-controller: localhost:9090", isEn: true));
        Assert.NotNull(CoreConfigBuilder.ValidateProfileMergeYaml("external-controller: '[::1]:9090'", isEn: true));

        // Templates are comment-only and normalize to null (no override)
        Assert.Null(CoreConfigBuilder.ValidateProfileMergeYaml(CoreConfigBuilder.BuildProfileOverrideTemplate(true, false), true));
        Assert.Null(CoreConfigBuilder.ValidateProfileMergeYaml(CoreConfigBuilder.BuildProfileOverrideTemplate(false, true), false));
        Assert.Null(CoreConfigBuilder.ValidateProfileMergeYaml("   \n# comment only\n", true));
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
}
