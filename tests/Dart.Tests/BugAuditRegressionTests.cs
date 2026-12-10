using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Xunit;

namespace Dart.Tests;

public sealed class BugAuditRegressionTests : IDisposable
{
    private readonly string _tempDir;

    public BugAuditRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dart-audit-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void DartTunService_WorkdirIsolation_BlocksExternalUiUnsafeProviderPathsAndSyncsCleanly()
    {
        // Reject external-ui / external-ui-url / external-doh-server in TUN service configs
        Assert.False(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(
            "mixed-port: 7890\nexternal-ui: C:\\Windows\\Temp\n", out _, out _));
        Assert.False(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(
            "mixed-port: 7890\nexternal-ui-url: https://evil.example/ui.zip\n", out _, out _));
        Assert.False(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(
            "mixed-port: 7890\nexternal-doh-server: /dns-query\n", out _, out _));

        // Reject provider paths attempting traversal, binary/DLL drops, or config/wintun clobber
        Assert.Null(ProxyProviderValidator.SafeProviderPath("config.yaml"));
        Assert.Null(ProxyProviderValidator.SafeProviderPath("wintun.dll"));
        Assert.Null(ProxyProviderValidator.SafeProviderPath("sub/wintun.dll"));
        Assert.Null(ProxyProviderValidator.SafeProviderPath("providers/payload.dll"));
        Assert.Null(ProxyProviderValidator.SafeProviderPath("providers/evil.exe"));
        Assert.Equal("providers/hk.yaml", ProxyProviderValidator.SafeProviderPath("./providers/hk.yaml"));

        Assert.False(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml("""
            mixed-port: 7890
            rule-providers:
              bad:
                type: http
                behavior: domain
                url: https://example.com/a.yaml
                path: ../evil.yaml
            """, out _, out _));

        Assert.False(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml("""
            mixed-port: 7890
            proxy-providers:
              bad:
                type: http
                url: https://example.com/p.yaml
                path: wintun.dll
            """, out _, out _));

        // Valid config with local file provider extracts localProviderFiles and syncs into isolated <pinnedDir>\workdir
        var validYaml = """
            mixed-port: 7890
            proxy-providers:
              local1:
                type: file
                path: providers/local-nodes.yaml
            """;
        Assert.True(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(validYaml, out var localFiles, out var err), err);
        Assert.Equal(["providers/local-nodes.yaml"], localFiles);

        var userCoreDir = Path.Combine(_tempDir, "user-core");
        var pinnedDir = Path.Combine(_tempDir, "protected-svc");
        Directory.CreateDirectory(Path.Combine(userCoreDir, "providers"));
        Directory.CreateDirectory(pinnedDir);
        File.WriteAllText(Path.Combine(userCoreDir, "config.yaml"), validYaml);
        File.WriteAllText(Path.Combine(userCoreDir, "providers", "local-nodes.yaml"), "proxies: []\n");
        File.WriteAllText(Path.Combine(userCoreDir, "wintun.dll"), "MALICIOUS-USER-DLL");
        File.WriteAllText(Path.Combine(userCoreDir, "fletch.fgd"), "FGD-STUB");
        var pinnedCore = Path.Combine(pinnedDir, "fletch.exe");
        File.WriteAllText(pinnedCore, "stub");

        var req = new TunHelperStartRequest
        {
            BinPath = pinnedCore,
            ConfigYamlPath = Path.Combine(userCoreDir, "config.yaml"),
            CoreDataDirectory = userCoreDir,
            RuntimeDirectory = _tempDir,
            EnableTun = true
        };
        ElevatedTunHelperServer.SyncProtectedWorkDirectory(pinnedCore, req, validYaml, localFiles, out var execWorkDir, out var execCfgPath);

        Assert.Equal(Path.Combine(pinnedDir, "workdir"), execWorkDir);
        Assert.True(File.Exists(execCfgPath));
        Assert.True(File.Exists(Path.Combine(execWorkDir, "providers", "local-nodes.yaml")));
        Assert.True(File.Exists(Path.Combine(execWorkDir, "fletch.fgd")));
        // Malicious user wintun.dll MUST NEVER be copied into the protected service workdir!
        Assert.False(File.Exists(Path.Combine(execWorkDir, "wintun.dll")));
    }

    [Fact]
    public async Task DartTunService_PipeAclAndIdentificationLevel_GrantLeastPrivilegeAndVerifyClient()
    {
        var currentSid = WindowsIdentity.GetCurrent().User?.Value;
        Assert.False(string.IsNullOrWhiteSpace(currentSid));

        // Pipe security must grant ownerSid only ReadWrite|Synchronize (never WriteDac, WriteOwner, or CreateNewInstance)
        var sec = ElevatedTunHelperServer.BuildRestrictedPipeSecurity(currentSid);
        var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();
        var ownerRule = Assert.Single(rules, r => string.Equals(r.IdentityReference.Value, currentSid, StringComparison.OrdinalIgnoreCase));
        Assert.True(ownerRule.PipeAccessRights.HasFlag(PipeAccessRights.ReadWrite));
        Assert.False(ownerRule.PipeAccessRights.HasFlag(PipeAccessRights.ChangePermissions));
        Assert.False(ownerRule.PipeAccessRights.HasFlag(PipeAccessRights.TakeOwnership));
        Assert.False(ownerRule.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));

        // Client connecting with TokenImpersonationLevel.Identification must still pass VerifyConnectedClientIdentity
        var pipeName = $"DartTunIdLevelTest_{Guid.NewGuid():N}";
        using var server = NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            inBufferSize: 8192,
            outBufferSize: 8192,
            sec);

        var procGate = new Lock();
        var serverTask = Task.Run(async () =>
        {
            using var acceptCts = new CancellationTokenSource(5000);
            await server.WaitForConnectionAsync(acceptCts.Token);
            return await ElevatedTunHelperServer.ServeConnectedClientAsync(
                server,
                expectedAuthToken: null,
                verifyOwnerSid: currentSid,
                jobHandle: 0,
                procGate,
                () => null,
                _ => { },
                () => Task.CompletedTask,
                acceptCts.Token);
        });

        using var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        await client.ConnectAsync(5000);

        using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);

        await writer.WriteLineAsync("PING");
        Assert.Equal("PONG", await reader.ReadLineAsync());

        await writer.WriteLineAsync("QUIT");
        Assert.Equal("BYE", await reader.ReadLineAsync());

        var (explicitQuit, authorized) = await serverTask;
        Assert.True(authorized);
        Assert.True(explicitQuit);
    }

    [Fact]
    public async Task OperationCoordinator_QueuedExclusiveDoesNotClobberActiveSlot_AndCancellableGuardCancels()
    {
        using var coord = new OperationCoordinator();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = coord.RunExclusiveAsync("lifecycle", async ct =>
        {
            firstEntered.TrySetResult();
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); }
            catch (OperationCanceledException)
            {
                firstCancelled.TrySetResult();
                throw;
            }
        });

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Queue a second non-preempting exclusive operation; it MUST NOT overwrite first's active slot!
        var second = coord.RunExclusiveAsync("lifecycle", async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }, cancelInFlight: false);

        await Task.Delay(30);
        await coord.CancelLaneAsync("lifecycle");

        await firstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        // AcquireCancellableGuardAsync must expose a token that cancels when CancelLaneAsync is called
        using var guard = await coord.AcquireCancellableGuardAsync("lifecycle");
        Assert.NotNull(guard);
        Assert.False(guard!.Token.IsCancellationRequested);
        await coord.CancelLaneAsync("lifecycle");
        Assert.True(guard.Token.IsCancellationRequested);
    }

    [Fact]
    public void AppStore_ReplaceSnapshotAndLegacyMigration_PreserveClashHostsAndDns()
    {
        var dirA = Path.Combine(_tempDir, "store-a");
        var storeA = new AppStore(dirA);
        var originalSub = new HydratedSubscription
        {
            Id = "sub-dns",
            Name = "DNS Sub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK-01", Type = "trojan", Server = "hk.example.com", Port = 443, Password = "pw" }],
            ClashHosts = new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                ["intranet.corp"] = ["10.0.0.5"]
            },
            ClashDns = new ProfileDnsConfig
            {
                Nameserver = ["https://1.1.1.1/dns-query"],
                DirectNameserver = ["223.5.5.5"]
            },
            Raw = null // No raw YAML: backup restore MUST serialize ClashHosts & ClashDns directly in payload JSON
        };
        storeA.SaveSubscription(originalSub, makeActiveIfNone: true);
        var snapshot = storeA.ExportSnapshot();

        var dirB = Path.Combine(_tempDir, "store-b");
        var storeB = new AppStore(dirB);
        storeB.ReplaceSnapshot(snapshot);

        var restored = storeB.GetSubscription("sub-dns");
        Assert.NotNull(restored);
        Assert.True(restored!.ClashHosts.TryGetValue("intranet.corp", out var ips));
        Assert.Equal(["10.0.0.5"], ips);
        Assert.NotNull(restored.ClashDns);
        Assert.Contains("https://1.1.1.1/dns-query", restored.ClashDns!.Nameserver);
    }

    [Fact]
    public async Task ClashYamlParser_ExpandsYamlMergeKeys_AndPreservesRuleProviderIntervalPathProxy()
    {
        var yaml = """
            proxy-base: &base_ss
              type: ss
              cipher: aes-256-gcm
              password: secret-password
              udp: true

            rp-base: &rp_defaults
              type: http
              behavior: domain
              format: yaml
              interval: 86400
              proxy: DIRECT

            proxies:
              - <<: *base_ss
                name: HK-Anchored
                server: hk.example.com
                port: 8388

            rule-providers:
              apple_domain:
                <<: *rp_defaults
                url: https://example.com/apple.yaml
                path: ./rules/apple.yaml

            rules:
              - RULE-SET,apple_domain,DIRECT
              - MATCH,PROXY
            """;

        var parsed = ClashYamlParser.Parse(yaml);
        Assert.True(parsed.IsClash);
        var node = Assert.Single(parsed.Nodes);
        Assert.Equal("HK-Anchored", node.Name);
        Assert.Equal("ss", node.Type);
        Assert.Equal("aes-256-gcm", node.Cipher);
        Assert.Equal("secret-password", node.Password);

        Assert.True(parsed.RuleProviders.TryGetValue("apple_domain", out var rp));
        Assert.Equal(86400, rp!.Interval);
        Assert.Equal("rules/apple.yaml", rp.Path);
        Assert.Equal("DIRECT", rp.Proxy);

        var profile = new HydratedSubscription
        {
            Id = "anchor-sub",
            Name = "Anchor Sub",
            Format = "clash",
            Nodes = parsed.Nodes,
            ClashRuleProviders = parsed.RuleProviders,
            ClashRules = parsed.Rules
        };
        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { UseBuiltinRules = false },
            HasGeoData = false
        });
        Assert.Contains("interval: 86400", built.Yaml);
        Assert.Contains("path: rules/apple.yaml", built.Yaml);
        Assert.Contains("proxy: DIRECT", built.Yaml);

        // Verify generated config passes Fletch validation when binary is present
        var store = new AppStore(Path.Combine(_tempDir, "anchor-core"));
        using var core = new CoreManager(store);
        if (core.ResolveBinaryPath() != null)
        {
            var (okFletch, outFletch) = await core.ValidateConfigYamlAsync(built.Yaml);
            Assert.True(okFletch, $"fletch --check failed:\n{outFletch}");
        }
    }

    [Fact]
    public async Task CoreConfigBuilder_FletchPcreLookaround_RegexComma_MissingGeoAsn_SmartRegionPseudo_AndDnsStrategy()
    {
        // 1. TrySplitClashRule must preserve commas inside regex quantifiers
        Assert.True(CoreConfigBuilder.TrySplitClashRule(
            "DOMAIN-REGEX,^cdn[0-9]{1,3}\\.example\\.com$,PROXY",
            out var rType, out var rPayload, out var rTarget, out var rExtras));
        Assert.Equal("DOMAIN-REGEX", rType);
        Assert.Equal("^cdn[0-9]{1,3}\\.example\\.com$", rPayload);
        Assert.Equal("PROXY", rTarget);
        Assert.Empty(rExtras);

        Assert.True(CoreConfigBuilder.TrySplitClashRule(
            "DOMAIN-REGEX,^a{2,4}\\.b\\.com$,DIRECT,no-resolve",
            out _, out var rPayload2, out var rTarget2, out var rExtras2));
        Assert.Equal("^a{2,4}\\.b\\.com$", rPayload2);
        Assert.Equal("DIRECT", rTarget2);
        Assert.Equal(["no-resolve"], rExtras2);

        // 2. SmartRegions + pseudo-node with flag, Fletch PCRE lookaround filter, IP-ASN without GeoData, DnsStrategy gating
        var profile = new HydratedSubscription
        {
            Id = "builder-reg",
            Name = "Builder Reg",
            Format = "clash",
            Nodes =
            [
                new ProxyNode { Name = "🇭🇰 剩余流量：100GB", Type = "trojan", Server = "info.example.com", Port = 443, Password = "pw" },
                new ProxyNode { Name = "🇺🇸 US-01", Type = "trojan", Server = "us.example.com", Port = 443, Password = "pw" },
                new ProxyNode { Name = "🇯🇵 JP-01", Type = "trojan", Server = "jp.example.com", Port = 443, Password = "pw" }
            ],
            PolicyGroups =
            [
                new PolicyGroup
                {
                    Name = "Non-US Group",
                    Type = "url-test",
                    IncludeAllProxies = true,
                    Filter = "(?i)^(?!.*US).*$" // PCRE negative lookahead unsupported by Rust regex crate
                }
            ],
            ClashRules =
            [
                "IP-ASN,13335,PROXY,no-resolve",
                "SRC-IP-ASN,15169,DIRECT",
                "DOMAIN-REGEX,^cdn[0-9]{1,3}\\.example\\.com$,Non-US Group",
                "MATCH,PROXY"
            ]
        };

        var builtFletch = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                UseBuiltinRules = false,
                EnableIpv6 = true,
                EnableDnsOverride = false,
                DnsStrategy = "prefer_ipv6", // Global dual-stack strategy applies even when EnableDnsOverride is false
                SmartRegions = ["HK"]        // Only the pseudo-node has 🇭🇰; Smart must fall back to real US/JP nodes!
            },
            HasGeoData = false
        });

        Assert.Contains("ipv6: true", builtFletch.Yaml);
        Assert.Contains("ip-version: ipv6-prefer", builtFletch.Yaml);
        Assert.DoesNotContain("IP-ASN,13335", builtFletch.Yaml);
        Assert.DoesNotContain("SRC-IP-ASN,15169", builtFletch.Yaml);
        Assert.Contains("DOMAIN-REGEX,^cdn[0-9]{1,3}\\.example\\.com$,Non-US Group", builtFletch.Yaml);
        Assert.DoesNotContain("(?!.*US)", builtFletch.Yaml);

        // Verify 🧠 Smart group did NOT trap the pseudo info node
        var smartLineIdx = builtFletch.Yaml.LastIndexOf(AppConstants.SmartGroup, StringComparison.Ordinal);
        var fbLineIdx = builtFletch.Yaml.LastIndexOf(AppConstants.FallbackGroup, StringComparison.Ordinal);
        Assert.True(smartLineIdx > 0 && fbLineIdx > smartLineIdx);
        var smartSection = builtFletch.Yaml[smartLineIdx..fbLineIdx];
        Assert.DoesNotContain("剩余流量", smartSection);
        Assert.Contains("🇺🇸 US-01", smartSection);
        Assert.Contains("🇯🇵 JP-01", smartSection);

        // Verify EnableIpv6=true emits distinct ip-version per DnsStrategy (ipv6_only / prefer_ipv6 / ipv4_only)
        var builtV6Only = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                EnableIpv6 = true,
                EnableDnsOverride = true,
                DnsStrategy = "ipv6_only"
            },
            HasGeoData = false
        });
        Assert.Contains("ip-version: ipv6", builtV6Only.Yaml);

        var builtV6Pref = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                EnableIpv6 = true,
                EnableDnsOverride = true,
                DnsStrategy = "prefer_ipv6"
            },
            HasGeoData = false
        });
        Assert.Contains("ip-version: ipv6-prefer", builtV6Pref.Yaml);

        var builtV4Only = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                EnableIpv6 = true,
                EnableDnsOverride = true,
                DnsStrategy = "ipv4_only"
            },
            HasGeoData = false
        });
        Assert.DoesNotContain("ipv6: true", builtV4Only.Yaml);
        Assert.Contains("ip-version: ipv4", builtV4Only.Yaml);

        // Validate Fletch YAMLs with real fletch.exe --check
        var store = new AppStore(Path.Combine(_tempDir, "fletch-regex-check"));
        using var core = new CoreManager(store);
        if (core.ResolveBinaryPath() != null)
        {
            var (ok, output) = await core.ValidateConfigYamlAsync(builtFletch.Yaml);
            Assert.True(ok, $"fletch --check rejected expanded PCRE group / regex rule:\n{output}");

            var (okV6Pref, outV6Pref) = await core.ValidateConfigYamlAsync(builtV6Pref.Yaml);
            Assert.True(okV6Pref, $"fletch --check rejected ip-version: ipv6-prefer:\n{outV6Pref}");
        }
    }

    [Fact]
    public void NodeRegionDetector_DistinguishesIndonesiaFromIndia_AndWordBoundaries()
    {
        Assert.Equal("ID", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "印度尼西亚 01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("ID", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "印度尼西亞 IPLC", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("IN", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "印度 01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("IN", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "india01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("US", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "Indiana-US-01", Server = "1.2.3.4", Port = 443 }));
        Assert.Equal("ZZ", NodeRegionDetector.DetectRegion(new ProxyNode { Name = "Indiana Node", Server = "1.2.3.4", Port = 443 }));
    }

    [Fact]
    public void ShareLinkParser_TrojanIpv6WithoutSni_StripsBracketsAndOmitsInvalidIpSni()
    {
        var v6NoSni = ShareLinkParser.ParseSingleLink("trojan://mypass@[2001:db8::1]:443#IPv6Node");
        Assert.NotNull(v6NoSni);
        Assert.Equal("2001:db8::1", v6NoSni!.Server);
        Assert.Null(v6NoSni.Servername);

        var v6WithSni = ShareLinkParser.ParseSingleLink("trojan://mypass@[2001:db8::1]:443?sni=tls.example.com#IPv6Sni");
        Assert.NotNull(v6WithSni);
        Assert.Equal("2001:db8::1", v6WithSni!.Server);
        Assert.Equal("tls.example.com", v6WithSni.Servername);

        var domainDefault = ShareLinkParser.ParseSingleLink("trojan://mypass@edge.example.com:443#DomainNode");
        Assert.NotNull(domainDefault);
        Assert.Equal("edge.example.com", domainDefault!.Servername);
    }

    [Fact]
    public async Task ClashApiClient_EscapesBackslashTrailingDot_AndDelayCacheRespectsEpochAndUrl()
    {
        var receivedRawTargets = new List<string>();
        var gate = new Lock();
        var probeDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverLoop = Task.Run(async () =>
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
                        var buf = new byte[4096];
                        var total = 0;
                        while (total < buf.Length)
                        {
                            var n = await stream.ReadAsync(buf.AsMemory(total), serverCts.Token);
                            if (n <= 0) break;
                            total += n;
                            if (buf.AsSpan(0, total).IndexOf("\r\n\r\n"u8) >= 0) break;
                        }
                        if (total <= 0) return;

                        var reqText = Encoding.ASCII.GetString(buf, 0, total);
                        var firstLine = reqText.Split("\r\n", StringSplitOptions.None)[0];
                        var rawTarget = firstLine.Split(' ')[1];
                        lock (gate) receivedRawTargets.Add(rawTarget);

                        if (rawTarget.Contains("EpochNode", StringComparison.Ordinal))
                        {
                            probeStarted.TrySetResult();
                            await probeDelay.Task.WaitAsync(serverCts.Token);
                        }

                        var body = rawTarget.Contains("url=https%3A%2F%2Falt.test", StringComparison.Ordinal)
                            ? """{"delay":222}"""
                            : """{"delay":111}""";
                        var respBytes = Encoding.UTF8.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
                        await stream.WriteAsync(respBytes, serverCts.Token);
                        await stream.FlushAsync(serverCts.Token);
                        try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                        using var dcts = new CancellationTokenSource(150);
                        try { while (await stream.ReadAsync(buf, dcts.Token) > 0) { } } catch { }
                    }
                });
            }
        });

        using var api = new ClashApiClient();
        api.Configure(port, "");

        // 1. Node name with backslash and trailing dot must arrive verbatim as %5C and .
        var weirdName = @"US\Node.";
        var delay1 = await api.TestNodeDelayAsync(weirdName, "https://primary.test", 4000, force: true);
        Assert.Equal(111, delay1);
        lock (gate)
        {
            Assert.Contains(receivedRawTargets, t => t.StartsWith("/proxies/US%5CNode./delay?", StringComparison.Ordinal));
        }

        // Different testUrl must NOT hit stale cache from primary.test
        var delayAlt = await api.TestNodeDelayAsync(weirdName, "https://alt.test", 4000, force: false);
        Assert.Equal(222, delayAlt);

        // 2. ClearDelayCaches() while a probe is in-flight must prevent the stale reply from repopulating cache
        var inflightTask = api.TestNodeDelayAsync("EpochNode", "https://primary.test", 4000, force: true);
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        api.ClearDelayCaches();
        probeDelay.TrySetResult();
        await inflightTask;
        Assert.Null(api.GetCachedDelay("EpochNode"));

        serverCts.Cancel();
        listener.Stop();
        try { await serverLoop; } catch { }
    }

    [Fact]
    public void ToolboxAndAnalytics_DnsParsing_PortRanges_MultiSubRedaction_ConnectionSort_AndNumericPorts()
    {
        // 1. Bare DNS host:port parsing
        ToolboxService.ParseBareDnsHostPort("223.5.5.5:5353", out var h1, out var p1);
        Assert.Equal("223.5.5.5", h1);
        Assert.Equal(5353, p1);
        ToolboxService.ParseBareDnsHostPort("[2001:4860:4860::8888]:8053", out var h2, out var p2);
        Assert.Equal("2001:4860:4860::8888", h2);
        Assert.Equal(8053, p2);
        ToolboxService.ParseBareDnsHostPort("2001:4860:4860::8888", out var h3, out var p3);
        Assert.Equal("2001:4860:4860::8888", h3);
        Assert.Equal(53, p3);

        // 2. DST-PORT ranges and slash lists
        Assert.True(ToolboxService.MatchesPortSpec("80/443", 443));
        Assert.True(ToolboxService.MatchesPortSpec("1000-2000", 1500));
        Assert.False(ToolboxService.MatchesPortSpec("1000-2000", 2001));
        Assert.True(ToolboxService.MatchesPortSpec("80/8000-8080", 8042));

        // 3. Multi-subscription secret harvesting: 1000+ nodes in sub1 must not crowd out sub2's URL path token
        var store = new AppStore(Path.Combine(_tempDir, "redact-store"));
        var manyNodes = Enumerable.Range(0, 900).Select(i => new ProxyNode
        {
            Name = $"N{i}",
            Type = "trojan",
            Server = $"node{i}.bulk.example.net",
            Port = 443,
            Password = $"pw-bulk-{i:D4}",
            Uuid = $"uuid-bulk-{i:D4}",
            Username = $"user-bulk-{i:D4}",
            ObfsPassword = $"obfs-bulk-{i:D4}",
            AuthStr = $"auth-bulk-{i:D4}"
        }).ToList();
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub1",
            Name = "Huge",
            Url = "https://sub1.example.com/api/v1/firstSecretToken999",
            Nodes = manyNodes
        }, makeActiveIfNone: true);
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub2",
            Name = "Second",
            Url = "https://sub2.example.com/api/v1/secondSecretPathToken888",
            Nodes = [new ProxyNode { Name = "S2", Type = "trojan", Server = "s2.example.com", Port = 443, Password = "pw2" }]
        });
        using var core = new CoreManager(store);
        using var api = new ClashApiClient();
        var toolbox = new ToolboxService(store, core, api, () => throw new NotSupportedException());
        var redacted = toolbox.RedactForExport("Log line leaking secondSecretPathToken888 and https://sub2.example.com/api/v1/secondSecretPathToken888");
        Assert.DoesNotContain("secondSecretPathToken888", redacted);

        // 4. ConnectionAnalytics chronological sorting (active vs closed & variable-length RFC3339Nano)
        var nowUtc = new DateTimeOffset(2026, 12, 1, 10, 5, 0, TimeSpan.Zero);
        var items = new List<ConnectionItem>
        {
            new() { Id = "older-closed", Start = "2026-12-01T10:00:00.1234567Z", ClosedAtUnixMs = nowUtc.AddMinutes(-2).ToUnixTimeMilliseconds() },
            new() { Id = "nano-earlier", Start = "2026-12-01T10:04:00.1234567Z" },
            new() { Id = "nano-later",   Start = "2026-12-01T10:04:00.9Z" }
        };
        var sortedDesc = ConnectionAnalytics.SortConnections(items, "time", descending: true, nowUtc);
        Assert.Equal(["nano-later", "nano-earlier", "older-closed"], sortedDesc.Select(x => x.Id).ToList());

        // 5. ConnectionMetadata numeric port JSON deserialization under NativeAOT context
        var connJson = """{"id":"c1","start":"2026-12-01T10:00:00Z","upload":1,"download":2,"metadata":{"host":"example.com","destinationIP":"1.1.1.1","destinationPort":443,"sourcePort":54321}}""";
        var conn = JsonSerializer.Deserialize(connJson, DartJsonContext.Default.ConnectionItem);
        Assert.NotNull(conn);
        Assert.Equal("443", conn!.Metadata.DestinationPort);
        Assert.Equal("54321", conn.Metadata.SourcePort);
    }

    [Fact]
    public async Task DartController_SetClashModeOutOfBlock_AndStaleNodeOverrideSelfHeals()
    {
        using var ctrl = new DartController(Path.Combine(_tempDir, "ctrl-mode"));
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "p1",
            Name = "Profile 1",
            Nodes = [new ProxyNode { Name = "HK-01", Type = "trojan", Server = "hk.example.com", Port = 443, Password = "pw" }]
        }, makeActiveIfNone: true);

        await ctrl.SetClashModeAsync("block");
        Assert.Equal("block", ctrl.Store.GetSettings().ClashMode);

        // Rapid transition out of block must not self-cancel
        await ctrl.SetClashModeAsync("rule");
        Assert.Equal("rule", ctrl.Store.GetSettings().ClashMode);

        // Stale pin pointing to a deleted node or different profile must self-heal
        ctrl.Store.SetNodeOverride(new ManagedNodeOverride
        {
            Name = "Deleted-Node",
            Group = AppConstants.AutoGroup,
            ProfileId = "p1"
        });
        Assert.Null(ctrl.ValidateActiveNodeOverride(AppConstants.AutoGroup, ["HK-01"]));
        Assert.Null(ctrl.Store.GetNodeOverride());

        ctrl.Store.SetNodeOverride(new ManagedNodeOverride
        {
            Name = "HK-01",
            Group = AppConstants.AutoGroup,
            ProfileId = "other-profile"
        });
        Assert.Null(ctrl.ValidateActiveNodeOverride(AppConstants.AutoGroup, ["HK-01"]));
        Assert.Null(ctrl.Store.GetNodeOverride());
    }

    [Fact]
    public async Task CoreConfigBuilder_TagsRemoteDohWithGlobalDetour_AndValidatesWithFletch()
    {
        const string sourceYaml = """
            dns:
              enable: true
              default-nameserver: [223.5.5.5]
              nameserver:
                - https://223.5.5.5/dns-query
              nameserver-policy:
                '+.example-overseas.test':
                  - https://1.1.1.1/dns-query#Proxy
                  - https://8.8.8.8/dns-query#🚀 节点选择
            proxies:
              - name: HK-01
                type: ss
                server: hk.example.com
                port: 8388
                cipher: aes-256-gcm
                password: secret
            proxy-groups:
              - name: 🚀 节点选择
                type: select
                proxies:
                  - HK-01
            rules:
              - GEOIP,CN,DIRECT
              - MATCH,🚀 节点选择
            """;

        var parsed = SubscriptionService.ParseContent(sourceYaml);
        var profile = new HydratedSubscription
        {
            Id = "dns-detour-reg",
            Name = "DNS Detour",
            Format = "clash",
            Nodes = parsed.Nodes,
            PolicyGroups = parsed.PolicyGroups,
            ClashRules = parsed.ClashRules,
            ClashDns = parsed.ClashDns
        };

        var builtRule = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                EnableTun = true,
                UseProfileDns = true,
                EnableDnsOverride = false,
                ClashMode = "rule"
            },
            HasGeoData = true
        });
        Assert.Contains("https://1.1.1.1/dns-query#GLOBAL", builtRule.Yaml);
        Assert.Contains("https://8.8.8.8/dns-query#GLOBAL", builtRule.Yaml);
        Assert.Contains("'+.example-overseas.test':", builtRule.Yaml);

        var builtDirect = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                EnableTun = true,
                UseProfileDns = true,
                EnableDnsOverride = false,
                ClashMode = "direct"
            },
            HasGeoData = true
        });
        Assert.DoesNotContain("#GLOBAL", builtDirect.Yaml);

        var builtCustomDomestic = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings
            {
                EnableTun = true,
                EnableDnsOverride = true,
                DnsRemote = "https://223.5.5.5/dns-query",
                ClashMode = "rule"
            },
            HasGeoData = true
        });
        Assert.Contains("https://223.5.5.5/dns-query#DIRECT", builtCustomDomestic.Yaml);
        Assert.DoesNotContain("https://223.5.5.5/dns-query#GLOBAL", builtCustomDomestic.Yaml);

        // Validate generated YAML with real fletch --check
        var store = new AppStore(Path.Combine(_tempDir, "dns-detour-validate"));
        using var core = new CoreManager(store);
        if (core.ResolveBinaryPath() != null)
        {
            var (okF, outF) = await core.ValidateConfigYamlAsync(builtRule.Yaml);
            Assert.True(okF, $"fletch --check failed:\n{outF}");
        }
    }

    [Fact]
    public async Task PolicyGroupNormalizer_PreservesDirectGroupSelections_AndExcludesInfoPseudoNodes()
    {
        var nodes = new List<ProxyNode>
        {
            new() { Name = "当前流量：105.72G / 500.00G", Type = "ss", Server = "1.1.1.1", Port = 443, Cipher = "aes-128-gcm", Password = "p" },
            new() { Name = "🇭🇰 HKG 01", Type = "ss", Server = "1.1.1.2", Port = 443, Cipher = "aes-128-gcm", Password = "p" }
        };
        var groups = new List<PolicyGroup>
        {
            new() { Name = "🎯Direct", Type = "select", Members = ["DIRECT", "🇭🇰 HKG 01"] },
            new() { Name = "Apple", Type = "select", Members = ["🎯Direct", "🇭🇰 HKG 01"] },
            new() { Name = "Streaming", Type = "select", Members = ["当前流量：105.72G / 500.00G", "🇭🇰 HKG 01"] },
            new() { Name = "Proxies", Type = "select", Members = ["🇭🇰 HKG 01"] }
        };

        var proxyNames = nodes.Select(n => n.Name).ToList();
        var prepared = PolicyGroupNormalizer.PrepareSourcePolicyGroups(groups, proxyNames, []);
        var effective = CoreConfigBuilder.BuildEffectiveOverrides(prepared, null);
        Assert.Equal("direct", effective["🎯Direct"]);
        Assert.Equal("direct", effective["Apple"]);
        Assert.Equal("proxy", effective["Proxies"]);
        Assert.Equal("source", effective.GetValueOrDefault("Streaming", "source"));

        var selections = new Dictionary<string, string> { ["Apple"] = "🎯Direct" };
        var applied = PolicyGroupNormalizer.ApplySourceGroupSelections(prepared, proxyNames, selections);
        Assert.Equal("direct", applied.Single(g => g.Name == "Apple").Default);
        Assert.All(applied, g => Assert.DoesNotContain("当前流量：105.72G / 500.00G", g.Members));

        using var ctrl = new DartController(Path.Combine(_tempDir, "ctrl-direct-groups"));
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-direct",
            Name = "Direct Test",
            Format = "clash",
            Nodes = nodes,
            PolicyGroups = groups,
            ClashRules = ["DOMAIN-SUFFIX,apple.com,Apple", "MATCH,Proxies"]
        }, makeActiveIfNone: true);
        ctrl.Store.UpdateSettings(s =>
        {
            s.RuleGroupSelections["Apple"] = "🎯Direct";
        });

        var viewDefault = await ctrl.GetPolicyGroupsViewAsync();
        Assert.Equal("DIRECT", viewDefault.Single(g => g.Name == "🎯Direct").CurrentOutbound);
        Assert.Equal("DIRECT", viewDefault.Single(g => g.Name == "Apple").CurrentOutbound);
        Assert.Equal(AppConstants.ProxyGroup, viewDefault.Single(g => g.Name == "Proxies").CurrentOutbound);

        // Even when Apple is explicitly switched to "source" mode, saved pick "🎯Direct" must resolve to "DIRECT" instead of Auto.
        ctrl.Store.UpdateSettings(s => s.RuleOverrides["Apple"] = "source");
        var viewSource = await ctrl.GetPolicyGroupsViewAsync();
        Assert.Equal("DIRECT", viewSource.Single(g => g.Name == "Apple").CurrentOutbound);
    }

    [Fact]
    public void ValidateSafeServiceConfigYaml_And_ClashYamlParser_HandleOver100kEventsAndRejectAnchorSmuggling()
    {
        // 1. ValidateSafeServiceConfigYaml must accept large config.yaml (>110,000 YAML parsing events) without hitting YamlDotNet's 100,000 MergingParser limit.
        var cfgSb = new StringBuilder(3_600_000);
        cfgSb.Append("""
            mixed-port: 7890
            proxy-providers:
              local1:
                type: file
                path: providers/local.yaml
            rules:
            """);
        cfgSb.Append('\n');
        for (var i = 0; i < 110_000; i++)
            cfgSb.Append("  - DOMAIN,h").Append(i).Append(".example.com,DIRECT\n");

        Assert.True(
            ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(cfgSb.ToString(), out var localFiles, out var cfgErr),
            cfgErr);
        Assert.Equal(["providers/local.yaml"], localFiles);

        // 2. ValidateSafeServiceConfigYaml must reject anchor/merge smuggling and multi-document smuggling.
        Assert.False(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml("""
            _hidden: &p
              external-ui: C:\Temp
            <<: *p
            """, out _, out _));
        Assert.False(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml("""
            _hidden: &prov
              bad:
                type: http
                path: ../evil.yaml
            rule-providers: *prov
            """, out _, out _));
        Assert.False(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml("""
            mixed-port: 7890
            ---
            external-ui: C:\Temp
            """, out _, out _));

        // 3. ClashYamlParser must parse large merged Clash subscriptions (>105,000 YAML parsing events) and ignore non-merge "<<" text.
        Assert.False(ClashYamlParser.HasPotentialYamlMergeKey("# <<Section>>\nproxies:\n  - { name: '<<VIP>>', type: ss }\n"));
        Assert.True(ClashYamlParser.HasPotentialYamlMergeKey("proxies:\n  - <<: *base\n"));

        var subSb = new StringBuilder(3_600_000);
        subSb.Append("""
            base: &base
              type: ss
              server: 1.2.3.4
              port: 443
              cipher: aes-256-gcm
              password: pw
            proxies:
              - name: N1
                <<: *base
            rules:
            """);
        subSb.Append('\n');
        for (var i = 0; i < 105_000; i++)
            subSb.Append("  - DOMAIN,s").Append(i).Append(".example.com,DIRECT\n");

        var parsed = ClashYamlParser.Parse(subSb.ToString());
        Assert.True(parsed.IsClash);
        Assert.Single(parsed.Nodes);
        Assert.Equal("N1", parsed.Nodes[0].Name);
        Assert.Equal("1.2.3.4", parsed.Nodes[0].Server);
        Assert.Equal(105_000, parsed.Rules.Count);
    }

    [Fact]
    public async Task FetchSubscriptionAsync_RecoversFromHttp403ViaUserAgentAndRouteFallback()
    {
        const string clashYaml = """
            proxies:
              - name: HK-Recovered
                type: ss
                server: 1.2.3.4
                port: 443
                cipher: aes-256-gcm
                password: secret
            """;

        static async Task ServeLoopAsync(TcpListener listener, Func<int, string, (int Status, string Body)> responder, CancellationToken ct)
        {
            var reqCount = 0;
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(ct); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            var stream = client.GetStream();
                            var buf = new byte[4096];
                            var sb = new StringBuilder();
                            while (true)
                            {
                                var n = await stream.ReadAsync(buf, ct);
                                if (n <= 0) break;
                                sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                                if (sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                            }

                            var idx = Interlocked.Increment(ref reqCount);
                            var (status, body) = responder(idx, sb.ToString());
                            var bodyBytes = Encoding.UTF8.GetBytes(body);
                            var statusText = status == 200 ? "OK" : "Forbidden";
                            var header = $"HTTP/1.1 {status} {statusText}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                            var headerBytes = Encoding.ASCII.GetBytes(header);
                            await stream.WriteAsync(headerBytes, ct);
                            await stream.WriteAsync(bodyBytes, ct);
                            await stream.FlushAsync(ct);
                            client.Client.Shutdown(SocketShutdown.Send);
                            while (await stream.ReadAsync(buf, ct) > 0) { }
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        }

        // Case 1: Origin returns HTTP 403 for first two User-Agents, then 200 OK on a later User-Agent.
        using var uaCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var uaListener = new TcpListener(IPAddress.Loopback, 0);
        uaListener.Start();
        try
        {
            var port = ((IPEndPoint)uaListener.LocalEndpoint).Port;
            var serverTask = ServeLoopAsync(uaListener, (n, _) => n <= 2 ? (403, "blocked") : (200, clashYaml), uaCts.Token);
            var res = await SubscriptionService.FetchSubscriptionAsync($"http://127.0.0.1:{port}/sub", proxyPort: 0, uaCts.Token);
            Assert.Equal("clash", res.Parsed.Format);
            Assert.Single(res.Parsed.Nodes);
            Assert.Equal("HK-Recovered", res.Parsed.Nodes[0].Name);
            uaCts.Cancel();
            uaListener.Stop();
            await serverTask;
        }
        finally { uaListener.Stop(); }

        // Case 2: Direct route returns HTTP 403 for every User-Agent, while fallbackProxyPort returns 200 OK Clash YAML.
        using var routeCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var direct403Listener = new TcpListener(IPAddress.Loopback, 0);
        var fallbackProxyListener = new TcpListener(IPAddress.Loopback, 0);
        direct403Listener.Start();
        fallbackProxyListener.Start();
        try
        {
            var originPort = ((IPEndPoint)direct403Listener.LocalEndpoint).Port;
            var proxyPort = ((IPEndPoint)fallbackProxyListener.LocalEndpoint).Port;
            var directTask = ServeLoopAsync(direct403Listener, (_, _) => (403, "cf-waf-block"), routeCts.Token);
            var proxyTask = ServeLoopAsync(fallbackProxyListener, (_, _) => (200, clashYaml), routeCts.Token);

            var res = await SubscriptionService.FetchSubscriptionAsync(
                $"http://127.0.0.1:{originPort}/sub",
                proxyPort: 0,
                routeCts.Token,
                fallbackProxyPort: proxyPort);
            Assert.Equal("clash", res.Parsed.Format);
            Assert.Single(res.Parsed.Nodes);
            Assert.Equal("HK-Recovered", res.Parsed.Nodes[0].Name);

            routeCts.Cancel();
            direct403Listener.Stop();
            fallbackProxyListener.Stop();
            await Task.WhenAll(directTask, proxyTask);
        }
        finally
        {
            direct403Listener.Stop();
            fallbackProxyListener.Stop();
        }
    }
}
