using System.Buffers.Binary;
using System.Diagnostics;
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
using Dart.Core.Services;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Xunit;

namespace Dart.Tests;

[CollectionDefinition("SerialHeavyProcessAndBenchmarks")]
public sealed class SerialHeavyProcessAndBenchmarksCollection;

[Collection("SerialHeavyProcessAndBenchmarks")]
public sealed class BugAuditRegressionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<Process> _spawnedProcesses = [];

    public BugAuditRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dart-audit-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        foreach (var proc in _spawnedProcesses)
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
            try { proc.Dispose(); } catch { }
        }
        _spawnedProcesses.Clear();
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

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Queue a second non-preempting exclusive operation; it MUST NOT overwrite first's active slot!
        var second = coord.RunExclusiveAsync("lifecycle", async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }, cancelInFlight: false);

        await Task.Delay(30);
        await coord.CancelLaneAsync("lifecycle");

        await firstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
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
        Assert.True(ProxyProtocolCatalog.TrySplitClashRule(
            "DOMAIN-REGEX,^cdn[0-9]{1,3}\\.example\\.com$,PROXY",
            out var rType, out var rPayload, out var rTarget, out var rExtras));
        Assert.Equal("DOMAIN-REGEX", rType);
        Assert.Equal("^cdn[0-9]{1,3}\\.example\\.com$", rPayload);
        Assert.Equal("PROXY", rTarget);
        Assert.Empty(rExtras);

        Assert.True(ProxyProtocolCatalog.TrySplitClashRule(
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
        Assert.True(ShareLinkParser.TryParseSingleLink("trojan://mypass@[2001:db8::1]:443#IPv6Node", out var v6NoSni, out _));
        Assert.NotNull(v6NoSni);
        Assert.Equal("2001:db8::1", v6NoSni!.Server);
        Assert.Null(v6NoSni.Servername);

        Assert.True(ShareLinkParser.TryParseSingleLink("trojan://mypass@[2001:db8::1]:443?sni=tls.example.com#IPv6Sni", out var v6WithSni, out _));
        Assert.NotNull(v6WithSni);
        Assert.Equal("2001:db8::1", v6WithSni!.Server);
        Assert.Equal("tls.example.com", v6WithSni.Servername);

        Assert.True(ShareLinkParser.TryParseSingleLink("trojan://mypass@edge.example.com:443#DomainNode", out var domainDefault, out _));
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
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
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

    [Fact]
    public async Task ToolboxService_CompareDns_PreservesIpv6AnswersWhenAResponseContainsCname()
    {
        static byte[] EncodeDnsName(string domain)
        {
            using var ms = new MemoryStream();
            foreach (var label in domain.Trim().TrimEnd('.').Split('.'))
            {
                var bytes = Encoding.ASCII.GetBytes(label);
                ms.WriteByte((byte)bytes.Length);
                ms.Write(bytes, 0, bytes.Length);
            }
            ms.WriteByte(0);
            return ms.ToArray();
        }

        static void WriteU16(Stream s, ushort v)
        {
            s.WriteByte((byte)(v >> 8));
            s.WriteByte((byte)(v & 0xFF));
        }

        static (string QName, ushort QType, int QuestionEnd) ParseQuery(byte[] q)
        {
            var sb = new StringBuilder();
            var off = 12;
            while (off < q.Length && q[off] != 0)
            {
                var len = q[off++];
                if (sb.Length > 0) sb.Append('.');
                sb.Append(Encoding.ASCII.GetString(q, off, len));
                off += len;
            }
            off++;
            var qtype = (ushort)((q[off] << 8) | q[off + 1]);
            return (sb.ToString().ToLowerInvariant(), qtype, off + 4);
        }

        static byte[] BuildWireResp(byte[] query, int qEnd, string owner, string cnameTarget, IPAddress? ip)
        {
            using var ms = new MemoryStream();
            var anCount = ip != null ? (ushort)2 : (ushort)1;
            ms.WriteByte(query[0]);
            ms.WriteByte(query[1]);
            ms.WriteByte(0x81); // QR=1, RD=1
            ms.WriteByte(0x80); // RA=1, RCODE=0 (NOERROR)
            WriteU16(ms, 1);    // QDCOUNT
            WriteU16(ms, anCount);
            WriteU16(ms, 0);    // NSCOUNT
            WriteU16(ms, 0);    // ARCOUNT
            ms.Write(query, 12, qEnd - 12);

            var ownerWire = EncodeDnsName(owner);
            var targetWire = EncodeDnsName(cnameTarget);
            ms.Write(ownerWire, 0, ownerWire.Length);
            WriteU16(ms, 5); // CNAME
            WriteU16(ms, 1); // IN
            WriteU16(ms, 0);
            WriteU16(ms, 60);
            WriteU16(ms, (ushort)targetWire.Length);
            ms.Write(targetWire, 0, targetWire.Length);

            if (ip != null)
            {
                var ipBytes = ip.GetAddressBytes();
                ms.Write(targetWire, 0, targetWire.Length);
                WriteU16(ms, ip.AddressFamily == AddressFamily.InterNetworkV6 ? (ushort)28 : (ushort)1);
                WriteU16(ms, 1);
                WriteU16(ms, 0);
                WriteU16(ms, 60);
                WriteU16(ms, (ushort)ipBytes.Length);
                ms.Write(ipBytes, 0, ipBytes.Length);
            }
            return ms.ToArray();
        }

        using var dnsServer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var dnsPort = ((IPEndPoint)dnsServer.Client.LocalEndPoint!).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                UdpReceiveResult req;
                try { req = await dnsServer.ReceiveAsync(serverCts.Token); }
                catch { break; }
                if (req.Buffer.Length < 17) continue;

                var (qname, qtype, qend) = ParseQuery(req.Buffer);
                byte[] resp;
                if (qname == "ipv6-cname.example.invalid")
                {
                    // A query returns NOERROR + CNAME + 0 A records; AAAA returns CNAME + 2001:db8::42
                    var ip = qtype == 28 ? IPAddress.Parse("2001:db8::42") : null;
                    resp = BuildWireResp(req.Buffer, qend, qname, "v6only.cdn.invalid", ip);
                }
                else
                {
                    // Dual-stack CNAME: A returns CNAME + 93.184.216.34; AAAA returns CNAME + 2001:db8::42
                    var ip = qtype == 1 ? IPAddress.Parse("93.184.216.34")
                        : qtype == 28 ? IPAddress.Parse("2001:db8::42") : null;
                    resp = BuildWireResp(req.Buffer, qend, qname, "dual.cdn.invalid", ip);
                }
                try { await dnsServer.SendAsync(resp, req.RemoteEndPoint, serverCts.Token); }
                catch { break; }
            }
        });

        try
        {
            var store = new AppStore(Path.Combine(_tempDir, "dns-cname-store"));
            store.UpdateSettings(s =>
            {
                s.DnsLocal = $"udp://127.0.0.1:{dnsPort}";
                s.DnsRemote = $"udp://127.0.0.1:{dnsPort}";
            });
            using var core = new CoreManager(store);
            using var api = new ClashApiClient();
            var toolbox = new ToolboxService(store, core, api, () => throw new NotSupportedException());

            // 1. IPv6-only CNAME: A returns CNAME with 0 A records; AAAA returns CNAME + 2001:db8::42
            var v6Only = await toolbox.CompareDnsAsync("ipv6-cname.example.invalid");
            var locV6 = Assert.Single(v6Only.Results, r => r.Id == "local");
            var remV6 = Assert.Single(v6Only.Results, r => r.Id == "remote");
            Assert.Equal("pass", locV6.Status);
            Assert.Equal("pass", remV6.Status);
            Assert.Contains("2001:db8::42", locV6.Answers);
            Assert.Contains("2001:db8::42", remV6.Answers);
            Assert.Equal("pass", v6Only.AssessmentStatus);
            Assert.Equal("no-anomaly", v6Only.AssessmentResult);

            // 2. Dual-stack CNAME: A returns CNAME + IPv4; AAAA returns CNAME + IPv6 -> both retained
            var dual = await toolbox.CompareDnsAsync("dual-cname.example.invalid");
            var locDual = Assert.Single(dual.Results, r => r.Id == "local");
            var remDual = Assert.Single(dual.Results, r => r.Id == "remote");
            Assert.Equal("pass", locDual.Status);
            Assert.Equal("pass", remDual.Status);
            Assert.Contains("93.184.216.34", locDual.Answers);
            Assert.Contains("2001:db8::42", locDual.Answers);
            Assert.Contains("93.184.216.34", remDual.Answers);
            Assert.Contains("2001:db8::42", remDual.Answers);
            Assert.Equal("pass", dual.AssessmentStatus);
            Assert.Equal("no-anomaly", dual.AssessmentResult);
        }
        finally
        {
            serverCts.Cancel();
            dnsServer.Close();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public void ToolboxService_FakeIpDetection_HandlesFallbackIpv4AndIpv6Ranges()
    {
        // 1. IsTunFakeIp recognizes 198.18.0.0/15, 100.127.0.0/16, and fc00::/18, and rejects out-of-range IPs
        Assert.True(ToolboxService.IsTunFakeIp(IPAddress.Parse("198.18.0.5")));
        Assert.True(ToolboxService.IsTunFakeIp(IPAddress.Parse("198.19.255.254")));
        Assert.True(ToolboxService.IsTunFakeIp(IPAddress.Parse("100.127.0.8")));
        Assert.True(ToolboxService.IsTunFakeIp(IPAddress.Parse("100.127.255.254")));
        Assert.True(ToolboxService.IsTunFakeIp(IPAddress.Parse("fc00::1234")));
        Assert.True(ToolboxService.IsTunFakeIp(IPAddress.Parse("fc00:3fff::1")));
        Assert.False(ToolboxService.IsTunFakeIp(IPAddress.Parse("fc00:4000::1")));
        Assert.False(ToolboxService.IsTunFakeIp(IPAddress.Parse("fc01::1")));
        Assert.False(ToolboxService.IsTunFakeIp(IPAddress.Parse("fd00::1")));
        Assert.False(ToolboxService.IsTunFakeIp(IPAddress.Parse("100.126.255.255")));
        Assert.False(ToolboxService.IsTunFakeIp(IPAddress.Parse("198.20.0.1")));

        // 2. AssessDnsAnomalies accepts fallback IPv4, IPv6 fc00::/18, and mixed Fake-IP answers on system
        foreach (var sysAnswers in new[]
        {
            new List<string> { "100.127.0.8" },
            new List<string> { "fc00::1234" },
            new List<string> { "fc00:3fff::1" },
            new List<string> { "198.18.0.5", "fc00::5" },
            new List<string> { "fc00::5", "142.250.190.46" }
        })
        {
            var (status, code, values) = ToolboxService.AssessDnsAnomalies([
                new DnsProbeItem { Id = "system", Status = "pass", Answers = sysAnswers },
                new DnsProbeItem { Id = "local", Status = "pass", Answers = ["142.250.190.46"] },
                new DnsProbeItem { Id = "remote", Status = "pass", Answers = ["142.250.190.46"] }
            ]);
            Assert.Equal("pass", status);
            Assert.Equal("no-anomaly", code);
            Assert.Empty(values);
        }

        // 3. IPv6 ULA outside fc00::/18 on system is still flagged as suspicious-private
        var (outStatus, outCode, outVals) = ToolboxService.AssessDnsAnomalies([
            new DnsProbeItem { Id = "system", Status = "pass", Answers = ["fc00:4000::1"] },
            new DnsProbeItem { Id = "local", Status = "pass", Answers = ["142.250.190.46"] },
            new DnsProbeItem { Id = "remote", Status = "pass", Answers = ["142.250.190.46"] }
        ]);
        Assert.Equal("warn", outStatus);
        Assert.Equal("suspicious-private", outCode);
        Assert.Contains("system:fc00:4000::1", outVals);

        // 4. Synthetic Fake-IP range returned by a non-system resolver is still flagged as suspicious-private
        var (locStatus, locCode, locVals) = ToolboxService.AssessDnsAnomalies([
            new DnsProbeItem { Id = "local", Status = "pass", Answers = ["fc00::1234"] },
            new DnsProbeItem { Id = "remote", Status = "pass", Answers = ["142.250.190.46"] }
        ]);
        Assert.Equal("warn", locStatus);
        Assert.Equal("suspicious-private", locCode);
        Assert.Contains("local:fc00::1234", locVals);
    }

    [Fact]
    public async Task ToolboxService_InspectRoute_IgnoresSrcIpCidrAsDestinationInOfflineAndLiveRules()
    {
        var store = new AppStore(Path.Combine(_tempDir, "route-src-store"));
        var profile = new HydratedSubscription
        {
            Id = "sub-src",
            Name = "Src Test",
            Nodes = [new ProxyNode { Name = "HK-01", Type = "trojan", Server = "hk.example.com", Port = 443, Password = "pw" }]
        };
        store.SaveSubscription(profile, makeActiveIfNone: true);
        store.UpdateSettings(s => { s.UseBuiltinRules = false; s.BlockQuic = false; });

        using var core = new CoreManager(store);
        using var api = new ClashApiClient();

        // 1. Offline CompiledRuleIndex: IP-CIDR,...,src must NOT match destination IP; falls through to MATCH as estimated
        var offlineBuilt = new BuiltCoreConfig
        {
            Rules = ["IP-CIDR,192.168.50.0/24,REJECT,src", $"MATCH,{AppConstants.ProxyGroup}"]
        };
        var offlineToolbox = new ToolboxService(store, core, api, () => Task.FromResult((profile, offlineBuilt)));
        var resOffline = await offlineToolbox.InspectRouteAsync("192.168.50.10");
        Assert.Equal("generated", resOffline.Source);
        Assert.Equal("MATCH", resOffline.MatchedType);
        Assert.Equal(AppConstants.ProxyGroup, resOffline.FinalOutbound);
        Assert.Equal("estimated", resOffline.Confidence);

        // 2. Offline IP-CIDR6 with no-resolve,src must also NOT match destination IPv6
        var offlineV6Built = new BuiltCoreConfig
        {
            Rules = ["IP-CIDR6,2001:db8:50::/48,REJECT,no-resolve,src", $"MATCH,{AppConstants.ProxyGroup}"]
        };
        var offlineV6Toolbox = new ToolboxService(store, core, api, () => Task.FromResult((profile, offlineV6Built)));
        var resOfflineV6 = await offlineV6Toolbox.InspectRouteAsync("2001:db8:50::10");
        Assert.Equal("MATCH", resOfflineV6.MatchedType);
        Assert.Equal(AppConstants.ProxyGroup, resOfflineV6.FinalOutbound);
        Assert.Equal("estimated", resOfflineV6.Confidence);

        // 3. Control: destination IP-CIDR without src still matches REJECT with exact confidence
        var destBuilt = new BuiltCoreConfig
        {
            Rules = ["IP-CIDR,192.168.50.0/24,REJECT,no-resolve", $"MATCH,{AppConstants.ProxyGroup}"]
        };
        var destToolbox = new ToolboxService(store, core, api, () => Task.FromResult((profile, destBuilt)));
        var resDest = await destToolbox.InspectRouteAsync("192.168.50.10");
        Assert.Equal("IP-CIDR", resDest.MatchedType);
        Assert.Equal("REJECT", resDest.FinalOutbound);
        Assert.Equal("exact", resDest.Confidence);

        // 4. Live /rules API mock returning "192.168.50.0/24,src" and IPv6 "2001:db8:50::/48,no-resolve,src"
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var rulesJson = $$"""
            {"rules":[
              {"type":"IP-CIDR","payload":"192.168.50.0/24,src","proxy":"REJECT"},
              {"type":"IPCIDR6","payload":"2001:db8:50::/48,no-resolve,src","proxy":"REJECT"},
              {"type":"Match","payload":"","proxy":"{{AppConstants.ProxyGroup}}"}
            ]}
            """;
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
                                if (buf.AsSpan(0, total).IndexOf("\r\n\r\n"u8) >= 0) break;
                            }
                            if (total <= 0) return;

                            var reqLine = Encoding.ASCII.GetString(buf, 0, total).Split("\r\n")[0];
                            var path = reqLine.Split(' ')[1];
                            var body = path.StartsWith("/configs", StringComparison.Ordinal) ? """{"mode":"rule"}"""
                                : path.StartsWith("/rules", StringComparison.Ordinal) ? rulesJson
                                : """{"proxies":{}}""";
                            var bodyBytes = Encoding.UTF8.GetBytes(body);
                            var hdr = Encoding.ASCII.GetBytes(
                                $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
                            await stream.WriteAsync(hdr, serverCts.Token);
                            await stream.WriteAsync(bodyBytes, serverCts.Token);
                            await stream.FlushAsync(serverCts.Token);
                            try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                            using var dcts = new CancellationTokenSource(150);
                            try { while (await stream.ReadAsync(buf, dcts.Token) > 0) { } } catch { }
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        try
        {
            api.Configure(port, "");
            var liveToolbox = new ToolboxService(store, core, api, () => throw new NotSupportedException())
            {
                IsCoreRunningOverride = () => true
            };

            var resLiveV4 = await liveToolbox.InspectRouteAsync("192.168.50.10");
            Assert.Equal("live", resLiveV4.Source);
            Assert.Equal("MATCH", resLiveV4.MatchedType);
            Assert.Equal(AppConstants.ProxyGroup, resLiveV4.FinalOutbound);
            Assert.Equal("estimated", resLiveV4.Confidence);

            var resLiveV6 = await liveToolbox.InspectRouteAsync("2001:db8:50::10");
            Assert.Equal("live", resLiveV6.Source);
            Assert.Equal("MATCH", resLiveV6.MatchedType);
            Assert.Equal(AppConstants.ProxyGroup, resLiveV6.FinalOutbound);
            Assert.Equal("estimated", resLiveV6.Confidence);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task ToolboxService_InspectRoute_MarksUnresolvedContextAndPortlessRulesAsEstimated()
    {
        var store = new AppStore(Path.Combine(_tempDir, "route-conf-store"));
        var profile = new HydratedSubscription
        {
            Id = "sub-conf",
            Name = "Conf Test",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK-01", Type = "trojan", Server = "hk.example.com", Port = 443, Password = "pw" }]
        };
        store.SaveSubscription(profile, makeActiveIfNone: true);
        store.UpdateSettings(s => { s.UseBuiltinRules = false; s.BlockQuic = false; });

        using var core = new CoreManager(store);
        using var api = new ClashApiClient();

        ToolboxService MakeToolbox(params string[] rules)
        {
            var built = new BuiltCoreConfig { Rules = [.. rules] };
            return new ToolboxService(store, core, api, () => Task.FromResult((profile, built)));
        }

        // 1. Omitted port before DST-PORT, or context-dependent rules before MATCH -> Confidence == "estimated"
        foreach (var rule in new[]
        {
            "DST-PORT,443,REJECT",
            "PROCESS-NAME,chrome.exe,DIRECT",
            "NETWORK,UDP,REJECT",
            "SRC-PORT,12345,DIRECT",
            "IN-TYPE,HTTP,DIRECT",
            "IP-ASN,13335,DIRECT",
            "UID,1000,DIRECT"
        })
        {
            var tb = MakeToolbox(rule, $"MATCH,{AppConstants.ProxyGroup}");
            var resIp = await tb.InspectRouteAsync("1.1.1.1");
            Assert.Null(resIp.DnsError);
            Assert.Equal("MATCH", resIp.MatchedType);
            Assert.Equal(AppConstants.ProxyGroup, resIp.FinalOutbound);
            Assert.Equal("estimated", resIp.Confidence);
        }

        foreach (var rule in new[]
        {
            "DST-PORT,443,REJECT",
            "PROCESS-NAME,chrome.exe,DIRECT",
            "NETWORK,UDP,REJECT"
        })
        {
            var tb = MakeToolbox(rule, $"MATCH,{AppConstants.ProxyGroup}");
            var resDom = await tb.InspectRouteAsync("example.com");
            Assert.Equal("MATCH", resDom.MatchedType);
            Assert.Equal(AppConstants.ProxyGroup, resDom.FinalOutbound);
            Assert.Equal("estimated", resDom.Confidence);
        }

        // 2. Explicit port (:80) with only DST-PORT,443,REJECT + MATCH (BlockQuic = false) -> "exact"
        var builtFromProfile = CoreConfigBuilder.Build(
            new HydratedSubscription
            {
                Id = "sub-conf-built",
                Name = "Conf Built",
                Format = "clash",
                Nodes = profile.Nodes,
                ClashRules = ["DST-PORT,443,REJECT", $"MATCH,{AppConstants.ProxyGroup}"]
            },
            new CoreConfigBuildOptions { Settings = store.GetSettings(), HasGeoData = true });
        var builtTb = new ToolboxService(store, core, api, () => Task.FromResult((profile, builtFromProfile)));

        var resIp80 = await builtTb.InspectRouteAsync("1.1.1.1:80");
        Assert.Null(resIp80.DnsError);
        Assert.Equal("MATCH", resIp80.MatchedType);
        Assert.Equal(AppConstants.ProxyGroup, resIp80.FinalOutbound);
        Assert.Equal("exact", resIp80.Confidence);

        var resIp443 = await builtTb.InspectRouteAsync("1.1.1.1:443");
        Assert.Null(resIp443.DnsError);
        Assert.Equal("DST-PORT", resIp443.MatchedType);
        Assert.Equal("REJECT", resIp443.FinalOutbound);
        Assert.Equal("exact", resIp443.Confidence);

        var resExample80 = await builtTb.InspectRouteAsync("example.com:80");
        Assert.Equal("MATCH", resExample80.MatchedType);
        Assert.Equal(AppConstants.ProxyGroup, resExample80.FinalOutbound);
        Assert.Equal(resExample80.DnsError == null && !resExample80.FakeIpFiltered ? "exact" : "estimated", resExample80.Confidence);

        var minimalTb = MakeToolbox("DST-PORT,443,REJECT", $"MATCH,{AppConstants.ProxyGroup}");
        var resLocal80 = await minimalTb.InspectRouteAsync("localhost:80");
        Assert.Null(resLocal80.DnsError);
        Assert.Equal("MATCH", resLocal80.MatchedType);
        Assert.Equal(AppConstants.ProxyGroup, resLocal80.FinalOutbound);
        Assert.Equal("exact", resLocal80.Confidence);
    }

    private sealed class FaultInjectableProxyBackend : ISystemProxyBackend
    {
        private ProxyRegistrySnapshot _state;
        public bool FailApply { get; set; }
        public bool FailRestore { get; set; }
        public bool FailDisable { get; set; }
        public int ApplyCount { get; private set; }
        public int RestoreCount { get; private set; }
        public int DisableCount { get; private set; }

        public FaultInjectableProxyBackend(ProxyRegistrySnapshot? initial = null) =>
            _state = CloneSnapshot(initial ?? new());

        public ProxyRegistrySnapshot Current => CloneSnapshot(_state);

        public ProxyRegistrySnapshot ReadSnapshot() => CloneSnapshot(_state);

        public void ApplyProxy(string server, string bypass)
        {
            ApplyCount++;
            if (FailApply) throw new UnauthorizedAccessException("Injected ApplyProxy registry failure.");
            _state = new()
            {
                Enable = new() { Exists = true, Value = "1" },
                Server = new() { Exists = true, Value = server },
                Override = new() { Exists = true, Value = bypass }
            };
        }

        public void RestoreSnapshot(ProxyRegistrySnapshot snapshot)
        {
            RestoreCount++;
            if (FailRestore) throw new UnauthorizedAccessException("Injected RestoreSnapshot registry failure.");
            _state = CloneSnapshot(snapshot);
        }

        public void DisableIfServerMatches(string server)
        {
            DisableCount++;
            if (FailDisable) throw new UnauthorizedAccessException("Injected DisableIfServerMatches registry failure.");
            if (_state.Server.Exists && string.Equals(_state.Server.Value?.Trim(), server.Trim(), StringComparison.OrdinalIgnoreCase))
                _state.Enable = new() { Exists = true, Value = "0" };
        }

        private static ProxyRegistrySnapshot CloneSnapshot(ProxyRegistrySnapshot s) => new()
        {
            OwnedServer = s.OwnedServer,
            Enable = new() { Exists = s.Enable.Exists, Value = s.Enable.Value },
            Server = new() { Exists = s.Server.Exists, Value = s.Server.Value },
            Override = new() { Exists = s.Override.Exists, Value = s.Override.Value }
        };
    }

    private sealed class CountingWriteStream : Stream
    {
        private long _count;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _count;
        public override long Position { get => _count; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _count += count;
        public override void Write(ReadOnlySpan<byte> buffer) => _count += buffer.Length;
        public override void WriteByte(byte value) => _count++;
    }

    private static Dictionary<string, string> SnapshotDirDigests(string directory) =>
        Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory)
                .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static p => Path.GetFileName(p), FileUtils.Sha256File, StringComparer.OrdinalIgnoreCase)
            : new(StringComparer.OrdinalIgnoreCase);

    private static void CopyDirectoryRecursive(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
            File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: true);
        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
            CopyDirectoryRecursive(subDir, Path.Combine(targetDir, Path.GetFileName(subDir)));
    }

    private static string? FindBundledFletchFile(string fileName)
    {
        for (var cur = new DirectoryInfo(AppContext.BaseDirectory); cur != null; cur = cur.Parent)
        {
            var candidate = Path.Combine(cur.FullName, "bin", "fletch", fileName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static byte[] BuildMinimalValidPeBytes(byte markerByte, int size = 512 * 1024 + 64)
    {
        var bytes = new byte[size];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3C, 4), 0x80);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(0x80, 4));
        bytes[0x120] = markerByte;
        return bytes;
    }

    private static byte[] BuildMinimalValidFgdBytes(ulong buildUnixSec)
    {
        var bytes = new byte[64];
        "FGD"u8.CopyTo(bytes.AsSpan(0, 3));
        bytes[3] = 0x02;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16, 8), 64);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(24, 8), 64);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32, 8), (ulong)bytes.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(40, 8), buildUnixSec);
        return bytes;
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public void Advance(TimeSpan delta) => _now += delta;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    [Fact]
    public void D01_LockedConfigWriteFailures_PreserveStateAcrossImmediateUnrelatedSaveAndRestart()
    {
        var dir = Path.Combine(_tempDir, "d01-three-read-matrix");
        Directory.CreateDirectory(dir);
        var store = new AppStore(dir);

        // Seed full store state: 2 subscriptions, custom rule-set, local rule, custom node, settings, active sub, selected node, and node override
        var sub1 = store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-primary",
            Name = "Primary Airport",
            Url = "https://sub.example.invalid/primary",
            Format = "clash",
            AutoUpdateMinutes = 90,
            UpdateViaProxy = true,
            Nodes = [new ProxyNode { Name = "HK-01", Type = "ss", Server = "hk1.example.invalid", Port = 8388, Cipher = "aes-256-gcm", Password = "pw1" }],
            ClashRules = ["DOMAIN-SUFFIX,alpha.test,DIRECT", $"MATCH,{AppConstants.ProxyGroup}"],
            ClashHosts = new Dictionary<string, List<string>>(StringComparer.Ordinal) { ["corp.internal"] = ["10.1.2.3"] },
            ClashDns = new ProfileDnsConfig { Nameserver = ["https://1.1.1.1/dns-query"] },
            Raw = "proxies:\n  - { name: HK-01, type: ss, server: hk1.example.invalid, port: 8388, cipher: aes-256-gcm, password: pw1 }\n"
        }, makeActiveIfNone: true);

        var sub2 = store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-secondary",
            Name = "Secondary Airport",
            Url = "https://sub.example.invalid/secondary",
            Format = "links",
            Nodes = [new ProxyNode { Name = "JP-01", Type = "trojan", Server = "jp1.example.invalid", Port = 443, Password = "pw2" }],
            Raw = "trojan://pw2@jp1.example.invalid:443#JP-01"
        }, makeActiveIfNone: false);

        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-1",
            Name = "Direct Domains",
            Url = "https://rules.example.invalid/direct.txt",
            Target = "direct",
            Enabled = true,
            AutoUpdateMinutes = 120,
            Rules = ["DOMAIN-SUFFIX,cn.example.test,DIRECT"]
        });

        store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "lr-1",
            Name = "Local Direct",
            Mode = "structured",
            MatchType = "domain_suffix",
            Values = ["local.example.test"],
            Target = "direct",
            Enabled = true
        });

        store.SaveCustomNode(new CustomNodeRecord
        {
            Id = "cn-1",
            Enabled = true,
            Node = new ProxyNode
            {
                Name = "Custom-SG",
                Type = "ss",
                Server = "sg.example.invalid",
                Port = 8388,
                Cipher = "aes-256-gcm",
                Password = "pwc"
            }
        });

        store.UpdateSettings(s =>
        {
            s.Language = "en";
            s.Theme = "light";
            s.MixedPort = 7895;
            s.EnableTun = false;
            s.ClashMode = "rule";
            s.LogLevel = "info";
        });

        store.CommitProfileActivation("sub-primary", clearIncompatibleOverride: true);
        store.CommitRoutingSelection(
            "HK-01",
            new ManagedNodeOverride { Name = "HK-01", ProfileId = "sub-primary", Group = AppConstants.SmartGroup },
            updateOverride: true);

        // Warm _cachedProfile on sub-primary before locking config.json
        var warmed = store.GetSubscription("sub-primary", includeRaw: false);
        Assert.NotNull(warmed);
        Assert.True(store.HasCachedProfile);

        var origMutVer = store.StoreMutationVersion;
        var origCustomVer = store.CustomNodesVersion;
        var origSettingsRev = store.SettingsRevision;
        var origSelectionRev = store.SelectionRevision;
        var origLocalRulesRev = store.LocalRulesRevision;
        var origProfileDigests = SnapshotDirDigests(store.ProfilesDirectory);
        var origRuleDigests = SnapshotDirDigests(store.RemoteRulesDirectory);
        var expectedSub1Raw = sub1.Raw;
        var expectedSub2Raw = sub2.Raw;

        static void AssertLockedFailure(Action act)
        {
            var ex = Assert.ThrowsAny<Exception>(act);
            Assert.True(ex is IOException or UnauthorizedAccessException,
                $"Expected IOException or UnauthorizedAccessException, got {ex.GetType().Name}: {ex.Message}");
        }

        // Lock config.json exclusively and execute the complete mutation matrix
        using (new FileStream(store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            AssertLockedFailure(() => store.RemoveSubscription("sub-primary"));
            AssertLockedFailure(() => store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-primary",
                Name = "Corrupted Update",
                Url = "https://sub.example.invalid/mutated",
                Format = "links",
                Nodes = [new ProxyNode { Name = "MUT-99", Type = "ss", Server = "9.9.9.9", Port = 8388, Cipher = "aes-128-gcm", Password = "bad" }],
                Raw = "ss://mutated-raw"
            }));
            AssertLockedFailure(() => store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-ghost",
                Name = "Ghost Sub",
                Format = "links",
                Nodes = [new ProxyNode { Name = "GHOST-01", Type = "ss", Server = "8.8.8.8", Port = 8388, Cipher = "aes-128-gcm", Password = "g" }],
                Raw = "ss://ghost-raw"
            }));
            AssertLockedFailure(() => store.TryUpdateSubscriptionMetadata("sub-primary", e =>
            {
                e.Name = "Renamed While Locked";
                e.Url = "https://sub.example.invalid/changed-url";
                e.AutoUpdateMinutes = 999;
                e.UpdateViaProxy = false;
            }));
            AssertLockedFailure(() => store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "crs-1",
                Name = "Mutated CRS",
                Url = "https://rules.example.invalid/mutated.txt",
                Target = "reject",
                Rules = ["DOMAIN-SUFFIX,mutated.test,REJECT"]
            }));
            AssertLockedFailure(() => store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "crs-ghost",
                Name = "Ghost CRS",
                Target = "proxy",
                Rules = ["DOMAIN-SUFFIX,ghost.test,PROXY"]
            }));
            AssertLockedFailure(() => store.RemoveCustomRuleSet("crs-1"));
            AssertLockedFailure(() => store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "lr-1",
                Name = "Mutated LR",
                Mode = "structured",
                MatchType = "domain_suffix",
                Values = ["mutated-lr.test"],
                Target = "reject",
                Enabled = false
            }));
            AssertLockedFailure(() => store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "lr-ghost",
                Name = "Ghost LR",
                Mode = "structured",
                MatchType = "domain_suffix",
                Values = ["ghost-lr.test"],
                Target = "reject",
                Enabled = true
            }));
            AssertLockedFailure(() => store.RemoveLocalRule("lr-1"));
            AssertLockedFailure(() => store.SaveCustomNode(new CustomNodeRecord
            {
                Id = "cn-1",
                Enabled = false,
                Node = new ProxyNode { Name = "Mutated-Custom", Type = "ss", Server = "7.7.7.7", Port = 8388, Cipher = "aes-128-gcm", Password = "bad" }
            }));
            AssertLockedFailure(() => store.SaveCustomNode(new CustomNodeRecord
            {
                Id = "cn-ghost",
                Enabled = true,
                Node = new ProxyNode { Name = "Ghost-Custom", Type = "ss", Server = "6.6.6.6", Port = 8388, Cipher = "aes-128-gcm", Password = "g" }
            }));
            AssertLockedFailure(() => store.RemoveCustomNode("cn-1"));
            AssertLockedFailure(() => store.UpdateSettings(s =>
            {
                s.Language = "zh";
                s.Theme = "dark";
                s.MixedPort = 17895;
                s.EnableTun = true;
                s.ClashMode = "global";
                s.LogLevel = "debug";
            }));
            AssertLockedFailure(() => store.CommitProfileActivation("sub-secondary", clearIncompatibleOverride: true));
            AssertLockedFailure(() => store.CommitRoutingSelection(
                "JP-01",
                new ManagedNodeOverride { Name = "JP-01", ProfileId = "sub-secondary", Group = AppConstants.AutoGroup },
                updateOverride: true));

            // READ 1: Immediate in-memory state, scalar settings, cached profile, revisions, and payload files unchanged
            Assert.Equal(origMutVer, store.StoreMutationVersion);
            Assert.Equal(origCustomVer, store.CustomNodesVersion);
            Assert.Equal(origSettingsRev, store.SettingsRevision);
            Assert.Equal(origSelectionRev, store.SelectionRevision);
            Assert.Equal(origLocalRulesRev, store.LocalRulesRevision);
            Assert.True(store.HasCachedProfile);

            Assert.Equal("en", store.CurrentLanguage);
            Assert.Equal("light", store.CurrentTheme);
            Assert.Equal(7895, store.CurrentMixedPort);
            Assert.False(store.CurrentEnableTun);
            Assert.Equal("rule", store.CurrentClashMode);
            var read1Settings = store.GetSettings();
            Assert.Equal("info", read1Settings.LogLevel);
            Assert.Equal("light", read1Settings.Theme);
            Assert.Equal(7895, read1Settings.MixedPort);

            Assert.Equal("sub-primary", store.ActiveSubId);
            Assert.Equal("HK-01", store.SelectedNode);
            var read1Override = store.GetNodeOverride();
            Assert.NotNull(read1Override);
            Assert.Equal("HK-01", read1Override!.Name);
            Assert.Equal("sub-primary", read1Override.ProfileId);
            Assert.Equal(AppConstants.SmartGroup, read1Override.Group);

            var read1Subs = store.ListSubscriptions();
            Assert.Equal(2, read1Subs.Count);
            Assert.Equal("Primary Airport", read1Subs.Single(s => s.Id == "sub-primary").Name);
            Assert.Equal("https://sub.example.invalid/primary", read1Subs.Single(s => s.Id == "sub-primary").Url);
            Assert.Equal(90, read1Subs.Single(s => s.Id == "sub-primary").AutoUpdateMinutes);
            Assert.True(read1Subs.Single(s => s.Id == "sub-primary").UpdateViaProxy);
            Assert.Equal("Secondary Airport", read1Subs.Single(s => s.Id == "sub-secondary").Name);

            var read1Cached = store.GetSubscription("sub-primary", includeRaw: false);
            Assert.NotNull(read1Cached);
            Assert.Equal("HK-01", Assert.Single(read1Cached!.Nodes).Name);
            var read1Raw = store.GetSubscription("sub-primary", includeRaw: true);
            Assert.NotNull(read1Raw);
            Assert.Equal(expectedSub1Raw, read1Raw!.Raw);
            Assert.Equal(expectedSub2Raw, store.GetSubscription("sub-secondary", includeRaw: true)!.Raw);

            var read1Crs = Assert.Single(store.ListCustomRuleSets());
            Assert.Equal("crs-1", read1Crs.Id);
            Assert.Equal("Direct Domains", read1Crs.Name);
            Assert.Equal(["DOMAIN-SUFFIX,cn.example.test,DIRECT"], store.GetCustomRuleSet("crs-1")!.Rules);

            var read1Lr = Assert.Single(store.ListLocalRules());
            Assert.Equal("lr-1", read1Lr.Id);
            Assert.Equal("Local Direct", read1Lr.Name);
            Assert.Equal(["local.example.test"], read1Lr.Values);
            Assert.True(read1Lr.Enabled);

            var read1Cn = Assert.Single(store.ListCustomNodes());
            Assert.Equal("cn-1", read1Cn.Id);
            Assert.Equal("Custom-SG", read1Cn.Node.Name);
            Assert.True(read1Cn.Enabled);

            Assert.Equal(origProfileDigests, SnapshotDirDigests(store.ProfilesDirectory));
            Assert.Equal(origRuleDigests, SnapshotDirDigests(store.RemoteRulesDirectory));
        }

        // Release lock and execute an unrelated save
        var updatedSettings = store.UpdateSettings(s => s.LogLevel = "warn");
        Assert.Equal("warn", updatedSettings.LogLevel);
        Assert.Equal(origMutVer + 1, store.StoreMutationVersion);
        Assert.Equal(origSettingsRev + 1, store.SettingsRevision);

        // READ 2: In-memory after unrelated save retains all original entities intact plus updated LogLevel
        Assert.Equal("warn", store.GetSettings().LogLevel);
        Assert.Equal("en", store.CurrentLanguage);
        Assert.Equal("light", store.CurrentTheme);
        Assert.Equal(7895, store.CurrentMixedPort);
        Assert.Equal("sub-primary", store.ActiveSubId);
        Assert.Equal("HK-01", store.SelectedNode);
        Assert.Equal("HK-01", store.GetNodeOverride()?.Name);
        Assert.Equal(2, store.ListSubscriptions().Count);
        Assert.Equal("Primary Airport", store.GetSubscription("sub-primary", includeRaw: true)!.Name);
        Assert.Equal(expectedSub1Raw, store.GetSubscription("sub-primary", includeRaw: true)!.Raw);
        Assert.Equal(expectedSub2Raw, store.GetSubscription("sub-secondary", includeRaw: true)!.Raw);
        Assert.Equal(["DOMAIN-SUFFIX,cn.example.test,DIRECT"], store.GetCustomRuleSet("crs-1")!.Rules);
        Assert.Equal("lr-1", Assert.Single(store.ListLocalRules()).Id);
        Assert.Equal("Custom-SG", Assert.Single(store.ListCustomNodes()).Node.Name);

        // READ 3: Brand-new AppStore reload from disk verifies complete persisted state + updated LogLevel
        var reloaded = new AppStore(dir);
        var reloadedSettings = reloaded.GetSettings();
        Assert.Equal("warn", reloadedSettings.LogLevel);
        Assert.Equal("en", reloadedSettings.Language);
        Assert.Equal("light", reloadedSettings.Theme);
        Assert.Equal(7895, reloadedSettings.MixedPort);
        Assert.False(reloadedSettings.EnableTun);
        Assert.Equal("rule", reloadedSettings.ClashMode);
        Assert.Equal("sub-primary", reloaded.ActiveSubId);
        Assert.Equal("HK-01", reloaded.SelectedNode);
        var reloadedOv = reloaded.GetNodeOverride();
        Assert.NotNull(reloadedOv);
        Assert.Equal("HK-01", reloadedOv!.Name);
        Assert.Equal("sub-primary", reloadedOv.ProfileId);
        Assert.Equal(AppConstants.SmartGroup, reloadedOv.Group);

        var reloadedSubs = reloaded.ListSubscriptions();
        Assert.Equal(2, reloadedSubs.Count);
        var reloadedSub1 = reloaded.GetSubscription("sub-primary", includeRaw: true);
        Assert.NotNull(reloadedSub1);
        Assert.Equal("Primary Airport", reloadedSub1!.Name);
        Assert.Equal("https://sub.example.invalid/primary", reloadedSub1.Url);
        Assert.Equal(90, reloadedSub1.AutoUpdateMinutes);
        Assert.True(reloadedSub1.UpdateViaProxy);
        Assert.Equal("HK-01", Assert.Single(reloadedSub1.Nodes).Name);
        Assert.Equal(["DOMAIN-SUFFIX,alpha.test,DIRECT", $"MATCH,{AppConstants.ProxyGroup}"], reloadedSub1.ClashRules);
        Assert.Equal(expectedSub1Raw, reloadedSub1.Raw);
        Assert.Equal(["10.1.2.3"], reloadedSub1.ClashHosts["corp.internal"]);
        Assert.Contains("https://1.1.1.1/dns-query", reloadedSub1.ClashDns!.Nameserver);

        var reloadedSub2 = reloaded.GetSubscription("sub-secondary", includeRaw: true);
        Assert.NotNull(reloadedSub2);
        Assert.Equal("JP-01", Assert.Single(reloadedSub2!.Nodes).Name);
        Assert.Equal(expectedSub2Raw, reloadedSub2.Raw);

        var reloadedCrs = reloaded.GetCustomRuleSet("crs-1");
        Assert.NotNull(reloadedCrs);
        Assert.Equal("Direct Domains", reloadedCrs!.Name);
        Assert.Equal(["DOMAIN-SUFFIX,cn.example.test,DIRECT"], reloadedCrs.Rules);

        var reloadedLr = Assert.Single(reloaded.ListLocalRules());
        Assert.Equal("lr-1", reloadedLr.Id);
        Assert.Equal("Local Direct", reloadedLr.Name);
        Assert.Equal(["local.example.test"], reloadedLr.Values);

        var reloadedCn = Assert.Single(reloaded.ListCustomNodes());
        Assert.Equal("cn-1", reloadedCn.Id);
        Assert.Equal("Custom-SG", reloadedCn.Node.Name);
        Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
    }

    [Fact]
    public void AppStore_BackupWriteFailureAndLockedOldPayload_PreservesRecoverabilityAndRetriesCleanup()
    {
        // Part 1: Lock config.json.bak while updating sub-a AND removing sub-b -> primary succeeds,
        // IsBackupDegraded == true, old payloads referenced by .bak survive PruneOrphanPayloads,
        // and corrupting config.json recovers full pre-degradation subscriptions + readable payloads/raw.
        var degradedDir = Path.Combine(_tempDir, "bak-degraded-matrix");
        Directory.CreateDirectory(degradedDir);
        var store = new AppStore(degradedDir);

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-a",
            Name = "Sub A V1",
            Format = "links",
            Nodes = [new ProxyNode { Name = "HK-A-V1", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-256-gcm", Password = "p1" }],
            Raw = "ss://sub-a-v1-raw"
        }, makeActiveIfNone: true);
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-b",
            Name = "Sub B V1",
            Format = "links",
            Nodes = [new ProxyNode { Name = "SG-B-V1", Type = "trojan", Server = "2.2.2.2", Port = 443, Password = "p2" }],
            Raw = "trojan://p2@2.2.2.2:443#SG-B-V1"
        }, makeActiveIfNone: false);
        Assert.False(store.IsBackupDegraded);

        var preDegradationFiles = SnapshotDirDigests(store.ProfilesDirectory);
        Assert.Equal(4, preDegradationFiles.Count);

        using (new FileStream(store.ConfigBackupPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var mutBefore = store.StoreMutationVersion;
            store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-a",
                Name = "Sub A V2",
                Format = "links",
                Nodes = [new ProxyNode { Name = "JP-A-V2", Type = "ss", Server = "3.3.3.3", Port = 8388, Cipher = "aes-256-gcm", Password = "p3" }],
                Raw = "ss://sub-a-v2-raw"
            });
            Assert.True(store.IsBackupDegraded);
            Assert.Equal(mutBefore + 1, store.StoreMutationVersion);

            Assert.True(store.RemoveSubscription("sub-b"));
            Assert.True(store.IsBackupDegraded);
            Assert.Equal(mutBefore + 2, store.StoreMutationVersion);

            // Live primary store reflects V2 of sub-a and removal of sub-b
            Assert.Single(store.ListSubscriptions());
            var liveV2 = store.GetSubscription("sub-a", includeRaw: true);
            Assert.NotNull(liveV2);
            Assert.Equal("JP-A-V2", Assert.Single(liveV2!.Nodes).Name);
            Assert.Equal("ss://sub-a-v2-raw", liveV2.Raw);
            Assert.Null(store.GetSubscription("sub-b", includeRaw: true));

            // Old payload files referenced by config.json.bak MUST survive PruneOrphanPayloads()
            store.PruneOrphanPayloads();
            foreach (var (fileName, digest) in preDegradationFiles)
            {
                var fullPath = Path.Combine(store.ProfilesDirectory, fileName);
                Assert.True(File.Exists(fullPath), $"Backup-referenced payload '{fileName}' must not be pruned while .bak is degraded.");
                Assert.Equal(digest, FileUtils.Sha256File(fullPath));
            }
        }

        // Corrupt primary config.json in a snapshot copy and verify full pre-degradation recovery from config.json.bak
        var corruptRecoveryDir = Path.Combine(_tempDir, "bak-degraded-corrupt-recovery");
        CopyDirectoryRecursive(degradedDir, corruptRecoveryDir);
        File.WriteAllText(Path.Combine(corruptRecoveryDir, "config.json"), "{corrupt-primary-index!!!");

        var recoveredStore = new AppStore(corruptRecoveryDir);
        var recoveredSubs = recoveredStore.ListSubscriptions();
        Assert.Equal(2, recoveredSubs.Count);

        var recA = recoveredStore.GetSubscription("sub-a", includeRaw: true);
        Assert.NotNull(recA);
        Assert.Equal("Sub A V1", recA!.Name);
        Assert.Equal("HK-A-V1", Assert.Single(recA.Nodes).Name);
        Assert.Equal("ss://sub-a-v1-raw", recA.Raw);

        var recB = recoveredStore.GetSubscription("sub-b", includeRaw: true);
        Assert.NotNull(recB);
        Assert.Equal("Sub B V1", recB!.Name);
        Assert.Equal("SG-B-V1", Assert.Single(recB.Nodes).Name);
        Assert.Equal("trojan://p2@2.2.2.2:443#SG-B-V1", recB.Raw);

        // Once config.json.bak is unlocked, a subsequent commit heals IsBackupDegraded and allows orphan pruning
        store.UpdateSettings(s => s.LogLevel = "warn");
        Assert.False(store.IsBackupDegraded);
        store.PruneOrphanPayloads();
        foreach (var fileName in preDegradationFiles.Keys)
            Assert.False(File.Exists(Path.Combine(store.ProfilesDirectory, fileName)));
        var healedLive = store.GetSubscription("sub-a", includeRaw: true);
        Assert.NotNull(healedLive);
        Assert.Equal("JP-A-V2", Assert.Single(healedLive!.Nodes).Name);
        Assert.Equal("ss://sub-a-v2-raw", healedLive.Raw);

        // Part 2: Locking old payload files during SaveSubscription (simulating in-flight reader / cleanup delete failure)
        var lockedPayloadDir = Path.Combine(_tempDir, "locked-old-payload-cleanup");
        Directory.CreateDirectory(lockedPayloadDir);
        var lockStore = new AppStore(lockedPayloadDir);

        lockStore.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-lock",
            Name = "Lock Test V1",
            Format = "links",
            Nodes = [new ProxyNode { Name = "V1-Node", Type = "ss", Server = "10.0.0.1", Port = 8388, Cipher = "aes-256-gcm", Password = "p1" }],
            Raw = "ss://lock-v1"
        }, makeActiveIfNone: true);

        var oldFiles = Directory.GetFiles(lockStore.ProfilesDirectory);
        var oldDataPath = Assert.Single(oldFiles, static f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
        var oldRawPath = Assert.Single(oldFiles, static f => f.EndsWith(".raw", StringComparison.OrdinalIgnoreCase));

        // Hold FileShare.Read (blocks delete, allows read/copy) on old data JSON and FileShare.None on old raw payload
        using (new FileStream(oldDataPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (new FileStream(oldRawPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var mutBeforeSave = lockStore.StoreMutationVersion;
            var savedV2 = lockStore.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-lock",
                Name = "Lock Test V2",
                Format = "links",
                Nodes = [new ProxyNode { Name = "V2-Node", Type = "ss", Server = "10.0.0.2", Port = 8388, Cipher = "aes-256-gcm", Password = "p2" }],
                Raw = "ss://lock-v2"
            });

            // Primary commit succeeds cleanly without throwing; new content is readable
            Assert.Equal(mutBeforeSave + 1, lockStore.StoreMutationVersion);
            Assert.False(lockStore.IsBackupDegraded);
            Assert.Equal("V2-Node", Assert.Single(savedV2.Nodes).Name);
            Assert.Equal("ss://lock-v2", savedV2.Raw);

            var readV2 = lockStore.GetSubscription("sub-lock", includeRaw: true);
            Assert.NotNull(readV2);
            Assert.Equal("V2-Node", Assert.Single(readV2!.Nodes).Name);
            Assert.Equal("ss://lock-v2", readV2.Raw);

            // Pruning while still locked must not throw, and locked old orphans remain until released
            lockStore.PruneOrphanPayloads();
            Assert.True(File.Exists(oldDataPath));
            Assert.True(File.Exists(oldRawPath));
        }

        // After releasing locks, PruneOrphanPayloads() cleanly deletes both old orphan files while keeping V2 readable
        lockStore.PruneOrphanPayloads();
        Assert.False(File.Exists(oldDataPath));
        Assert.False(File.Exists(oldRawPath));

        var reopenedLockStore = new AppStore(lockedPayloadDir);
        var persistedV2 = reopenedLockStore.GetSubscription("sub-lock", includeRaw: true);
        Assert.NotNull(persistedV2);
        Assert.Equal("V2-Node", Assert.Single(persistedV2!.Nodes).Name);
        Assert.Equal("ss://lock-v2", persistedV2.Raw);
    }

    [Fact]
    public void D04_BackupService_Exact64MiB_PlusOneByte_ObjectCaps_AndRepeatRestore()
    {
        // 1. Exact 64 MiB (BackupService.MaxBackupBytes) export, select, restore, byte-exact raw verification, and 64 MiB + 1 rejection
        var exactDir = Path.Combine(_tempDir, "d04-exact-64mib");
        Directory.CreateDirectory(exactDir);
        var store = new AppStore(exactDir);
        var history = new ProfileHistoryStore(exactDir);
        var backups = new BackupService(store, history);
        const long fixedUpdatedAt = 1_700_000_000_000L;

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-64m",
            Name = "Exact 64MiB",
            Format = "links",
            UpdatedAt = fixedUpdatedAt,
            Nodes = [new ProxyNode { Name = "HK-64M", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }],
            Raw = ""
        }, makeActiveIfNone: true);

        var probePath = Path.Combine(exactDir, "probe-64m.json");
        backups.ExportBackup(probePath);
        var baseLen = new FileInfo(probePath).Length;
        File.Delete(probePath);

        var padLen = (int)(BackupService.MaxBackupBytes - baseLen);
        Assert.True(padLen > 64);
        const string prefix = "D04-EXACT-64MIB-PREFIX-";
        const string suffix = "-D04-EXACT-64MIB-SUFFIX";
        var exactRaw = prefix + new string('A', padLen - prefix.Length - suffix.Length) + suffix;
        Assert.Equal(padLen, exactRaw.Length);
        var expectedRawDigest = FileUtils.Sha256Hex(exactRaw);

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-64m",
            Name = "Exact 64MiB",
            Format = "links",
            UpdatedAt = fixedUpdatedAt,
            Nodes = [new ProxyNode { Name = "HK-64M", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }],
            Raw = exactRaw
        });

        var exactBackupPath = Path.Combine(exactDir, "exact-64mib-backup.json");
        backups.ExportBackup(exactBackupPath);
        Assert.Equal(BackupService.MaxBackupBytes, new FileInfo(exactBackupPath).Length);
        var exactBackupDigest = FileUtils.Sha256File(exactBackupPath);
        Assert.Empty(Directory.GetFiles(exactDir, "*.tmp-*"));

        // Wipe store, select & restore exact 64 MiB backup, and verify byte-exact raw content
        Assert.True(store.RemoveSubscription("sub-64m"));
        Assert.Empty(store.ListSubscriptions());
        var exactSummary = backups.SelectBackupFile(exactBackupPath);
        Assert.Equal(1, exactSummary.Configs);
        Assert.Equal(1, exactSummary.Nodes);
        backups.CommitPreparedRestore(backups.PrepareRestore(exactSummary.Token));

        var restored64m = store.GetSubscription("sub-64m", includeRaw: true);
        Assert.NotNull(restored64m);
        Assert.Equal(exactRaw.Length, restored64m!.Raw!.Length);
        Assert.StartsWith(prefix, restored64m.Raw, StringComparison.Ordinal);
        Assert.EndsWith(suffix, restored64m.Raw, StringComparison.Ordinal);
        Assert.Equal(expectedRawDigest, FileUtils.Sha256Hex(restored64m.Raw));

        // Add 1 single byte (MaxBackupBytes + 1) -> ExportBackup throws InvalidDataException, leaves existing valid target untouched byte-for-byte, zero .tmp-*
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-64m",
            Name = "Exact 64MiB",
            Format = "links",
            UpdatedAt = fixedUpdatedAt,
            Nodes = [new ProxyNode { Name = "HK-64M", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }],
            Raw = exactRaw + "Z"
        });
        using (var counter = new CountingWriteStream())
        {
            JsonSerializer.Serialize(counter, new BackupDocument
            {
                Kind = "dart-network-control-backup",
                SchemaVersion = 1,
                AppVersion = AppConstants.AppVersion,
                CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
                Data = store.ExportSnapshot()
            }, DartJsonContext.Default.BackupDocument);
            Assert.Equal(BackupService.MaxBackupBytes + 1, counter.Length);
        }
        var exOverExport = Assert.Throws<InvalidDataException>(() => backups.ExportBackup(exactBackupPath));
        Assert.Contains("64 MB", exOverExport.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(BackupService.MaxBackupBytes, new FileInfo(exactBackupPath).Length);
        Assert.Equal(exactBackupDigest, FileUtils.Sha256File(exactBackupPath));
        Assert.Empty(Directory.GetFiles(exactDir, "*.tmp-*"));

        // Synthetic 64 MiB + 1 file rejected by both LoadAndValidateBackup and SelectBackupFile
        var syntheticOverPath = Path.Combine(exactDir, "synthetic-64mib-plus-1.json");
        File.Copy(exactBackupPath, syntheticOverPath, overwrite: true);
        using (var fs = new FileStream(syntheticOverPath, FileMode.Append, FileAccess.Write, FileShare.None))
            fs.WriteByte((byte)' ');
        Assert.Equal(BackupService.MaxBackupBytes + 1, new FileInfo(syntheticOverPath).Length);
        Assert.Throws<InvalidDataException>(() => BackupService.LoadAndValidateBackup(syntheticOverPath));
        Assert.Throws<InvalidDataException>(() => backups.SelectBackupFile(syntheticOverPath));

        // Delete large 64 MiB temp files immediately to keep temp footprint small
        FileUtils.TryDelete(syntheticOverPath);
        FileUtils.TryDelete(exactBackupPath);

        // 2. < 64 MiB data exceeding collection count cap (501 tiny subscriptions) rejected symmetrically on ExportBackup and import
        var capDir = Path.Combine(_tempDir, "d04-cap-501");
        Directory.CreateDirectory(capDir);
        var oversizedIndex = new AppStoreIndex
        {
            SchemaVersion = AppStore.CurrentSchemaVersion,
            Subscriptions = [.. Enumerable.Range(0, AppStore.MaxSubscriptions + 1).Select(i => new SubscriptionIndexEntry
            {
                Id = $"tiny-sub-{i:D3}",
                Name = $"Tiny {i:D3}",
                Format = "links",
                UpdatedAt = fixedUpdatedAt,
                ObjectGeneration = i + 1
            })],
            NextObjectGeneration = AppStore.MaxSubscriptions + 2
        };
        File.WriteAllText(
            Path.Combine(capDir, "config.json"),
            JsonSerializer.Serialize(oversizedIndex, DartJsonContext.Default.AppStoreIndex));

        var capStore = new AppStore(capDir);
        Assert.Equal(AppStore.MaxSubscriptions + 1, capStore.ListSubscriptions().Count);
        var capBackups = new BackupService(capStore, new ProfileHistoryStore(capDir));

        var preservedTarget = Path.Combine(capDir, "existing-valid-backup.json");
        var preservedContent = """{"kind":"dart-network-control-backup","schemaVersion":1,"appVersion":"3.1.1","createdAt":"2026-01-01T00:00:00.0000000+00:00","data":{"settings":{},"subscriptions":[],"customRuleSets":[],"localRules":[],"customNodes":[]}}""";
        File.WriteAllText(preservedTarget, preservedContent);
        var preservedDigest = FileUtils.Sha256File(preservedTarget);

        var capExportEx = Assert.Throws<InvalidDataException>(() => capBackups.ExportBackup(preservedTarget));
        Assert.Contains("500", capExportEx.Message, StringComparison.Ordinal);
        Assert.Equal(preservedDigest, FileUtils.Sha256File(preservedTarget));
        Assert.Empty(Directory.GetFiles(capDir, "*.tmp-*"));

        var capImportFile = Path.Combine(capDir, "cap-501-import.json");
        var capImportDoc = new BackupDocument
        {
            Kind = "dart-network-control-backup",
            SchemaVersion = 1,
            AppVersion = AppConstants.AppVersion,
            CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
            Data = new BackupData
            {
                Subscriptions = [.. Enumerable.Range(0, AppStore.MaxSubscriptions + 1).Select(i => new HydratedSubscription
                {
                    Id = $"tiny-sub-{i:D3}",
                    Name = $"Tiny {i:D3}",
                    Format = "links",
                    Nodes = []
                })]
            }
        };
        File.WriteAllText(capImportFile, JsonSerializer.Serialize(capImportDoc, DartJsonContext.Compact.BackupDocument));
        Assert.True(new FileInfo(capImportFile).Length < BackupService.MaxBackupBytes);
        Assert.Throws<InvalidDataException>(() => BackupService.LoadAndValidateBackup(capImportFile));
        Assert.Throws<InvalidDataException>(() => capBackups.SelectBackupFile(capImportFile));

        // 3. Expired selection token, modified-after-selection digest mismatch, corrupt JSON, and repeated restore of the same valid backup file
        var roundTripDir = Path.Combine(_tempDir, "d04-tamper-repeat");
        Directory.CreateDirectory(roundTripDir);
        var rtStore = new AppStore(roundTripDir);
        var rtHistory = new ProfileHistoryStore(roundTripDir);
        var rtClock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var rtBackups = new BackupService(rtStore, rtHistory, rtClock);

        rtStore.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-rt",
            Name = "RoundTrip Sub",
            Format = "links",
            Nodes = [new ProxyNode { Name = "RT-HK", Type = "ss", Server = "1.2.3.4", Port = 8388, Cipher = "aes-256-gcm", Password = "pw-rt" }],
            Raw = "ss://rt-raw-v1"
        }, makeActiveIfNone: true);
        rtStore.UpdateSettings(s => s.Theme = "dark");

        var validBackupPath = Path.Combine(roundTripDir, "valid-rt-backup.json");
        rtBackups.ExportBackup(validBackupPath);
        var validBackupText = File.ReadAllText(validBackupPath);

        // 3a. Expired selection token rejected on PrepareRestore AND CommitPreparedRestore
        var expSel1 = rtBackups.SelectBackupFile(validBackupPath);
        rtClock.Advance(TimeSpan.FromMinutes(11));
        var expEx1 = Assert.Throws<InvalidOperationException>(() => rtBackups.PrepareRestore(expSel1.Token));
        Assert.Contains("expired", expEx1.Message, StringComparison.OrdinalIgnoreCase);

        var expSel2 = rtBackups.SelectBackupFile(validBackupPath);
        var preparedBeforeExpiry = rtBackups.PrepareRestore(expSel2.Token);
        rtClock.Advance(TimeSpan.FromMinutes(11));
        var expEx2 = Assert.Throws<InvalidOperationException>(() => rtBackups.CommitPreparedRestore(preparedBeforeExpiry));
        Assert.Contains("expired", expEx2.Message, StringComparison.OrdinalIgnoreCase);

        // 3b. Modified-after-selection digest mismatch rejected and invalidates token
        var tamperSel = rtBackups.SelectBackupFile(validBackupPath);
        File.WriteAllText(validBackupPath, validBackupText + " ");
        var tamperEx = Assert.Throws<InvalidOperationException>(() => rtBackups.CommitPreparedRestore(rtBackups.PrepareRestore(tamperSel.Token)));
        Assert.Contains("changed on disk", tamperEx.Message, StringComparison.OrdinalIgnoreCase);
        File.WriteAllText(validBackupPath, validBackupText);
        Assert.Throws<InvalidOperationException>(() => rtBackups.CommitPreparedRestore(rtBackups.PrepareRestore(tamperSel.Token)));

        // 3c. Corrupt JSON and wrong kind/schemaVersion rejected cleanly
        var corruptJsonPath = Path.Combine(roundTripDir, "corrupt.json");
        File.WriteAllText(corruptJsonPath, "{ \"kind\": \"dart-network-control-backup\", \"data\": ");
        Assert.ThrowsAny<JsonException>(() => rtBackups.SelectBackupFile(corruptJsonPath));

        var wrongKindPath = Path.Combine(roundTripDir, "wrong-kind.json");
        File.WriteAllText(wrongKindPath, """{"kind":"wrong-kind","schemaVersion":1,"data":{"subscriptions":[],"customRuleSets":[],"localRules":[]}}""");
        Assert.Throws<InvalidDataException>(() => rtBackups.SelectBackupFile(wrongKindPath));

        var wrongSchemaPath = Path.Combine(roundTripDir, "wrong-schema.json");
        File.WriteAllText(wrongSchemaPath, """{"kind":"dart-network-control-backup","schemaVersion":99,"data":{"subscriptions":[],"customRuleSets":[],"localRules":[]}}""");
        Assert.Throws<InvalidDataException>(() => rtBackups.SelectBackupFile(wrongSchemaPath));

        // 3d. Repeated restore of the same valid backup file (fresh selection each time) succeeds cleanly while reusing old token fails
        rtStore.UpdateSettings(s => s.Theme = "light");
        rtStore.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-rt",
            Name = "Modified Before Restore 1",
            Format = "links",
            Nodes = [new ProxyNode { Name = "RT-TEMP", Type = "ss", Server = "5.5.5.5", Port = 8388, Cipher = "aes-256-gcm", Password = "pw-tmp" }],
            Raw = "ss://rt-modified-1"
        });

        var selRepeat1 = rtBackups.SelectBackupFile(validBackupPath);
        rtBackups.CommitPreparedRestore(rtBackups.PrepareRestore(selRepeat1.Token));
        Assert.Equal("dark", rtStore.GetSettings().Theme);
        Assert.Equal("RT-HK", Assert.Single(rtStore.GetSubscription("sub-rt", includeRaw: true)!.Nodes).Name);
        Assert.Equal("ss://rt-raw-v1", rtStore.GetSubscription("sub-rt", includeRaw: true)!.Raw);
        Assert.True(rtHistory.Has("sub-rt"));
        Assert.Equal("RT-TEMP", Assert.Single(rtHistory.Load("sub-rt")!.Nodes).Name);

        // Single-use token cannot be replayed
        Assert.Throws<InvalidOperationException>(() => rtBackups.CommitPreparedRestore(rtBackups.PrepareRestore(selRepeat1.Token)));

        // Re-selecting the same valid backup file after mutating store restores cleanly a second time
        Assert.True(rtStore.RemoveSubscription("sub-rt"));
        rtStore.UpdateSettings(s => s.Theme = "system");
        var selRepeat2 = rtBackups.SelectBackupFile(validBackupPath);
        rtBackups.CommitPreparedRestore(rtBackups.PrepareRestore(selRepeat2.Token));
        Assert.Equal("dark", rtStore.GetSettings().Theme);
        var restoredAgain = rtStore.GetSubscription("sub-rt", includeRaw: true);
        Assert.NotNull(restoredAgain);
        Assert.Equal("RT-HK", Assert.Single(restoredAgain!.Nodes).Name);
        Assert.Equal("ss://rt-raw-v1", restoredAgain.Raw);
    }

    [Fact]
    public async Task CrashRecovery_AbruptTerminationAcrossPhases_AndRepeatedInterruption_ConvergeCleanly()
    {
        // (a) Real child-process abrupt termination: child writes staged candidate payload + "Prepared" TransactionJournal
        //     entry and is killed abruptly before config.json commit -> recovery preserves old index/payload and protects/cleans staged candidate safely.
        var phaseADir = Path.Combine(_tempDir, "crash-phase-a");
        Directory.CreateDirectory(phaseADir);
        var initialStore = new AppStore(phaseADir);
        initialStore.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-crash",
            Name = "Stable V1",
            Format = "links",
            Nodes = [new ProxyNode { Name = "V1-Stable", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-256-gcm", Password = "pw1" }],
            Raw = "ss://stable-v1-raw"
        }, makeActiveIfNone: true);
        var configBeforeChildDigest = FileUtils.Sha256File(initialStore.ConfigPath);
        var v1FilesBeforeChild = SnapshotDirDigests(initialStore.ProfilesDirectory);

        const string candidateFileName = "sub-crash-stagedcandidate00112233.json";
        var candidatePath = Path.Combine(initialStore.ProfilesDirectory, candidateFileName);
        var candidatePayloadJson = JsonSerializer.Serialize(new SubscriptionPayload
        {
            Nodes = [new ProxyNode { Name = "V2-Uncommitted", Type = "ss", Server = "2.2.2.2", Port = 8388, Cipher = "aes-256-gcm", Password = "pw2" }]
        }, DartJsonContext.Compact.SubscriptionPayload);

        const string childTxId = "tx-abrupt-child-01";
        var journalDocJson = JsonSerializer.Serialize(new PendingTransactionJournal
        {
            Version = TransactionJournal.CurrentVersion,
            Records =
            [
                new PendingTransactionRecord
                {
                    TransactionId = childTxId,
                    OperationType = "profile_refresh",
                    ResourceId = "sub-crash",
                    PreviousValue = "rev-1",
                    TargetValue = "rev-2",
                    Phase = "Prepared",
                    ProtectedFiles = [candidateFileName],
                    CreatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    RetryCount = 0
                }
            ]
        }, DartJsonContext.Default.PendingTransactionJournal);

        var proxyDummyPath = Path.Combine(phaseADir, "proxy-dummy.json");
        var childExitCode = await RunChildAndWaitForAbruptExitAsync(
            "s0_stage_prepared_and_kill",
            phaseADir,
            proxyDummyPath,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [EnvAbruptCandidatePath] = candidatePath,
                [EnvAbruptCandidateJson] = candidatePayloadJson,
                [EnvAbruptJournalPath] = Path.Combine(phaseADir, TransactionJournal.JournalFileName),
                [EnvAbruptJournalJson] = journalDocJson
            });
        Assert.NotEqual(0, childExitCode);
        Assert.True(File.Exists(candidatePath));
        Assert.True(File.Exists(Path.Combine(phaseADir, TransactionJournal.JournalFileName)));

        // Recovery after abrupt child kill: old config.json and V1 payloads remain intact, and staged candidate is protected while journal entry is pending
        var recoveredPhaseAStore = new AppStore(phaseADir);
        Assert.Equal(configBeforeChildDigest, FileUtils.Sha256File(recoveredPhaseAStore.ConfigPath));
        var recoveredSub = recoveredPhaseAStore.GetSubscription("sub-crash", includeRaw: true);
        Assert.NotNull(recoveredSub);
        Assert.Equal("V1-Stable", Assert.Single(recoveredSub!.Nodes).Name);
        Assert.Equal("ss://stable-v1-raw", recoveredSub.Raw);

        var recoveredJournal = new TransactionJournal(phaseADir);
        var pendingTx = Assert.Single(recoveredJournal.ListPending());
        Assert.Equal(childTxId, pendingTx.TransactionId);
        Assert.Equal("Prepared", pendingTx.Phase);
        Assert.True(TransactionJournal.TryGetProtectedPayloadFiles(phaseADir, out var protectedPhaseA));
        Assert.Contains(candidateFileName, protectedPhaseA);

        recoveredPhaseAStore.PruneOrphanPayloads();
        Assert.True(File.Exists(candidatePath), "Staged candidate protected by Prepared journal entry must survive pruning until transaction completes.");

        // Completing transaction releases protection; pruning cleans staged candidate while preserving V1 index & payloads
        Assert.True(recoveredJournal.Complete(childTxId));
        Assert.False(recoveredJournal.Complete(childTxId)); // Idempotent repeat complete
        Assert.Empty(recoveredJournal.ListPending());
        recoveredPhaseAStore.PruneOrphanPayloads();
        Assert.False(File.Exists(candidatePath));
        Assert.Equal(v1FilesBeforeChild, SnapshotDirDigests(recoveredPhaseAStore.ProfilesDirectory));

        // (b) UpdateCoreBinary interrupted with truncated/corrupt runtime\fletch\fletch.exe and valid PE fletch.exe.prev
        var phaseBDir = Path.Combine(_tempDir, "crash-phase-b-core");
        var emptyBundledDir = Path.Combine(_tempDir, "crash-empty-bundled");
        Directory.CreateDirectory(phaseBDir);
        Directory.CreateDirectory(emptyBundledDir);
        var storeB = new AppStore(phaseBDir);
        using var coreB = new CoreManager(storeB, bundledBinDirectory: emptyBundledDir);

        var bundledExe = FindBundledFletchFile(AppConstants.FletchBinaryName);
        var prevPeBytes = bundledExe != null ? await File.ReadAllBytesAsync(bundledExe) : BuildMinimalValidPeBytes(0x5A);
        var expectedPeDigest = FileUtils.Sha256Hex(prevPeBytes);
        var runtimeExe = Path.Combine(coreB.FletchDirectory, AppConstants.FletchBinaryName);

        await File.WriteAllBytesAsync(runtimeExe, prevPeBytes.AsSpan(0, 64).ToArray()); // Truncated/corrupt PE
        await File.WriteAllTextAsync(coreB.FletchVersionMarkerPath, "9.9.9-crashed");
        await File.WriteAllBytesAsync(coreB.FletchPreviousBinaryPath, prevPeBytes);
        await File.WriteAllTextAsync(coreB.FletchPreviousVersionMarkerPath, "1.8.0-good");

        // Simulated interruption during first recovery attempt (locked target binary) leaves .prev intact for retry
        using (new FileStream(runtimeExe, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(coreB.RestorePreviousCoreBinaryIfBroken());
            Assert.True(File.Exists(coreB.FletchPreviousBinaryPath));
            Assert.True(File.Exists(coreB.FletchPreviousVersionMarkerPath));
        }

        // Next recovery restores valid PE fletch.exe + version marker; repeated call is 100% idempotent
        Assert.True(coreB.RestorePreviousCoreBinaryIfBroken());
        Assert.True(FileUtils.IsValidPeExecutable(runtimeExe, 512 * 1024));
        Assert.Equal(expectedPeDigest, FileUtils.Sha256File(runtimeExe));
        Assert.Equal(runtimeExe, coreB.ResolveBinaryPath(bypassCache: true));
        Assert.Equal("1.8.0-good", await File.ReadAllTextAsync(coreB.FletchVersionMarkerPath));
        Assert.False(File.Exists(coreB.FletchPreviousBinaryPath));
        Assert.False(File.Exists(coreB.FletchPreviousVersionMarkerPath));

        Assert.False(coreB.RestorePreviousCoreBinaryIfBroken());
        Assert.Equal(expectedPeDigest, FileUtils.Sha256File(runtimeExe));
        Assert.Equal("1.8.0-good", await File.ReadAllTextAsync(coreB.FletchVersionMarkerPath));

        // (c) UpdateGeoData interrupted with corrupt fletch.fgd and valid fletch.fgd.prev
        var bundledFgd = FindBundledFletchFile(AppConstants.FletchGeoDataFileName);
        var prevFgdBytes = bundledFgd != null && FileUtils.IsValidFletchGeoFile(bundledFgd)
            ? await File.ReadAllBytesAsync(bundledFgd)
            : BuildMinimalValidFgdBytes(1_735_689_600UL);
        var expectedFgdDigest = FileUtils.Sha256Hex(prevFgdBytes);

        await File.WriteAllTextAsync(coreB.FletchGeoDataPath, "FGD-corrupt-interrupted");
        await File.WriteAllBytesAsync(coreB.FletchPreviousGeoDataPath, prevFgdBytes);

        // Simulated interruption while locked preserves fletch.fgd.prev for subsequent boot retry
        using (new FileStream(coreB.FletchGeoDataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(coreB.RestorePreviousGeoDataIfBroken());
            Assert.True(File.Exists(coreB.FletchPreviousGeoDataPath));
        }

        // Retry restores valid fletch.fgd; repeated call is 100% idempotent
        Assert.True(coreB.RestorePreviousGeoDataIfBroken());
        Assert.True(FileUtils.IsValidFletchGeoFile(coreB.FletchGeoDataPath));
        Assert.Equal(expectedFgdDigest, FileUtils.Sha256File(coreB.FletchGeoDataPath));
        Assert.False(File.Exists(coreB.FletchPreviousGeoDataPath));

        Assert.False(coreB.RestorePreviousGeoDataIfBroken());
        Assert.Equal(expectedFgdDigest, FileUtils.Sha256File(coreB.FletchGeoDataPath));

        // (d) TransactionJournal retry cap (maxRetries: 2) stops infinite retry loops and preserves redaction
        var phaseDDir = Path.Combine(_tempDir, "crash-phase-d-journal");
        Directory.CreateDirectory(phaseDDir);
        var journalD = new TransactionJournal(phaseDDir);
        var redactedTx = journalD.Begin(
            operationType: "crash_recovery_cap",
            resourceId: "https://user:topsecret99@sub.example.invalid/feed?token=leakToken42",
            previousValue: "password=superSecretPass",
            targetValue: "Authorization: Bearer secretJwtValue\nmultiline-payload",
            phase: "Prepared",
            protectedFiles: ["safe-payload.json", "https://evil.invalid/path?secret=nope"]);

        Assert.Equal(0, redactedTx.RetryCount);
        Assert.Null(redactedTx.ResourceId);
        Assert.Null(redactedTx.PreviousValue);
        Assert.Null(redactedTx.TargetValue);
        Assert.Equal(["safe-payload.json"], redactedTx.ProtectedFiles);

        var persistedJournalRaw = await File.ReadAllTextAsync(journalD.JournalPath);
        Assert.DoesNotContain("topsecret99", persistedJournalRaw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sub.example.invalid", persistedJournalRaw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("leakToken42", persistedJournalRaw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("superSecretPass", persistedJournalRaw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secretJwtValue", persistedJournalRaw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("evil.invalid", persistedJournalRaw, StringComparison.OrdinalIgnoreCase);

        Assert.True(journalD.TryIncrementRetry(redactedTx.TransactionId, maxRetries: 2));
        Assert.True(new TransactionJournal(phaseDDir).TryIncrementRetry(redactedTx.TransactionId, maxRetries: 2));
        Assert.False(new TransactionJournal(phaseDDir).TryIncrementRetry(redactedTx.TransactionId, maxRetries: 2));
        Assert.False(new TransactionJournal(phaseDDir).TryIncrementRetry(redactedTx.TransactionId, maxRetries: 2));
        Assert.Equal(2, Assert.Single(new TransactionJournal(phaseDDir).ListPending()).RetryCount);
        Assert.True(new TransactionJournal(phaseDDir).Complete(redactedTx.TransactionId));
        Assert.Empty(new TransactionJournal(phaseDDir).ListPending());

        // (e) SystemProxyService crash-heal with mock ISystemProxyBackend across fault, recovery, and idempotent 3rd call
        var phaseEDir = Path.Combine(_tempDir, "crash-phase-e-proxy");
        Directory.CreateDirectory(phaseEDir);
        var preDartSnapshot = new ProxyRegistrySnapshot
        {
            Enable = new ProxyRegistryValue { Exists = true, Value = "1" },
            Server = new ProxyRegistryValue { Exists = true, Value = "corp-proxy.internal:8080" },
            Override = new ProxyRegistryValue { Exists = true, Value = "*.corp.internal;<local>" }
        };
        var backend = new FaultInjectableProxyBackend(preDartSnapshot);

        // Session 1 enables owned system proxy then "crashes" without disabling
        var storeE1 = new AppStore(phaseEDir);
        using (var svc1 = new SystemProxyService(storeE1, backend))
        {
            Assert.True(await svc1.EnableOwnedProxyAsync(7890));
            Assert.Equal("127.0.0.1:7890", backend.Current.Server.Value);
            Assert.Equal("1", backend.Current.Enable.Value);
        }

        // Session 2 boots from persisted AppStore with stale OwnedSystemProxyServer
        var storeE2 = new AppStore(phaseEDir);
        var (staleServer, staleRestore) = storeE2.GetSystemProxyOwnership();
        Assert.Equal("127.0.0.1:7890", staleServer);
        Assert.Equal("corp-proxy.internal:8080", staleRestore?.Server.Value);

        using var svc2 = new SystemProxyService(storeE2, backend);
        Assert.True(svc2.HasPendingUnrestoredOwnership);

        // Boot heal #1: injected registry failure preserves persisted ownership for next retry
        backend.FailRestore = true;
        backend.FailDisable = true;
        Assert.False(await svc2.TryHealStaleProxyOnBootAsync());
        Assert.True(svc2.HasPendingUnrestoredOwnership);
        Assert.Equal("127.0.0.1:7890", new AppStore(phaseEDir).GetSystemProxyOwnership().Server);

        // Boot heal #2: fault clears -> restores original pre-Dart snapshot and clears ownership
        backend.FailRestore = false;
        backend.FailDisable = false;
        Assert.True(await svc2.TryHealStaleProxyOnBootAsync());
        Assert.False(svc2.HasPendingUnrestoredOwnership);
        Assert.Null(storeE2.GetSystemProxyOwnership().Server);
        Assert.Null(new AppStore(phaseEDir).GetSystemProxyOwnership().Server);
        Assert.Equal("1", backend.Current.Enable.Value);
        Assert.Equal("corp-proxy.internal:8080", backend.Current.Server.Value);
        Assert.Equal("*.corp.internal;<local>", backend.Current.Override.Value);

        // Boot heal #3: idempotent no-op (no extra registry writes)
        var restoresAfterHeal = backend.RestoreCount;
        var disablesAfterHeal = backend.DisableCount;
        Assert.True(await svc2.TryHealStaleProxyOnBootAsync());
        Assert.False(svc2.HasPendingUnrestoredOwnership);
        Assert.Equal(restoresAfterHeal, backend.RestoreCount);
        Assert.Equal(disablesAfterHeal, backend.DisableCount);
        Assert.Equal("corp-proxy.internal:8080", backend.Current.Server.Value);
    }

    // =========================================================================
    // Wave 3B (Item 05): Real OS Child-Process Abrupt-Exit (Process.Kill) &
    // Two-Consecutive-Startup Recovery Verification Across All 5 Interruption Points
    // =========================================================================

    private const string EnvAbruptScenario = "DART_ABRUPT_EXIT_SCENARIO";
    private const string EnvAbruptDir = "DART_ABRUPT_EXIT_DIR";
    private const string EnvAbruptProxyFile = "DART_ABRUPT_EXIT_PROXY_FILE";
    private const string EnvAbruptBackupFile = "DART_ABRUPT_EXIT_BACKUP_FILE";
    private const string EnvAbruptPrevHash = "DART_ABRUPT_EXIT_PREV_HASH";
    private const string EnvAbruptTargetHash = "DART_ABRUPT_EXIT_TARGET_HASH";
    private const string EnvAbruptCandidatePath = "DART_ABRUPT_EXIT_CAND_PATH";
    private const string EnvAbruptCandidateJson = "DART_ABRUPT_EXIT_CAND_JSON";
    private const string EnvAbruptJournalPath = "DART_ABRUPT_EXIT_JRN_PATH";
    private const string EnvAbruptJournalJson = "DART_ABRUPT_EXIT_JRN_JSON";

    private sealed record AbruptExitSummaryRow(
        string Scenario,
        string InterruptionPoint,
        string PreCrashRevOrActive,
        string JournalProgression,
        string StateProgression,
        string Verified);

    private static void LogAbruptExitSummary(params AbruptExitSummaryRow[] rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[AbruptExit-Item05] Scenario | Interruption Point | Pre-Crash Rev/Active | Journal Before -> R1 -> R2 | State R1 -> R2 | Verified");
        foreach (var r in rows)
        {
            sb.Append("[AbruptExit-Item05] ")
                .Append(r.Scenario).Append(" | ")
                .Append(r.InterruptionPoint).Append(" | ")
                .Append(r.PreCrashRevOrActive).Append(" | ")
                .Append(r.JournalProgression).Append(" | ")
                .Append(r.StateProgression).Append(" | ")
                .AppendLine(r.Verified);
        }
        Console.Write(sb.ToString());
    }

    private static string FormatJournalState(IReadOnlyList<PendingTransactionRecord> records) =>
        records.Count == 0
            ? "empty"
            : string.Join("+", records.Select(static r => $"{r.OperationType}:{r.Phase}(retry={r.RetryCount})"));

    private static string? FindBundledBinDirectory()
    {
        var fletchExe = FindBundledFletchFile(AppConstants.FletchBinaryName);
        if (string.IsNullOrEmpty(fletchExe)) return null;
        var fletchDir = Path.GetDirectoryName(fletchExe);
        return string.IsNullOrEmpty(fletchDir) ? null : Path.GetDirectoryName(fletchDir);
    }

    private static (int PortA, int PortB) AllocateTwoFreePorts()
    {
        using var l1 = new TcpListener(IPAddress.Loopback, 0);
        using var l2 = new TcpListener(IPAddress.Loopback, 0);
        l1.Start();
        l2.Start();
        return (((IPEndPoint)l1.LocalEndpoint).Port, ((IPEndPoint)l2.LocalEndpoint).Port);
    }

    private sealed class FileBackedSystemProxyBackend : ISystemProxyBackend
    {
        private readonly string _stateJsonPath;
        private readonly Lock _gate = new();

        public FileBackedSystemProxyBackend(string stateJsonPath, ProxyRegistrySnapshot? initial = null)
        {
            _stateJsonPath = Path.GetFullPath(stateJsonPath);
            if (initial != null)
            {
                WriteLocked(CloneSnapshot(initial));
            }
            else if (!File.Exists(_stateJsonPath))
            {
                WriteLocked(new ProxyRegistrySnapshot());
            }
        }

        public ProxyRegistrySnapshot ReadSnapshot()
        {
            lock (_gate) return ReadLocked();
        }

        public void ApplyProxy(string server, string bypass)
        {
            lock (_gate)
            {
                WriteLocked(new ProxyRegistrySnapshot
                {
                    Enable = new() { Exists = true, Value = "1" },
                    Server = new() { Exists = true, Value = server },
                    Override = new() { Exists = true, Value = bypass }
                });
            }
        }

        public void RestoreSnapshot(ProxyRegistrySnapshot snapshot)
        {
            lock (_gate) WriteLocked(CloneSnapshot(snapshot));
        }

        public void DisableIfServerMatches(string server)
        {
            lock (_gate)
            {
                var cur = ReadLocked();
                if (cur.Server.Exists && string.Equals(cur.Server.Value?.Trim(), server.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    cur.Enable = new() { Exists = true, Value = "0" };
                    WriteLocked(cur);
                }
            }
        }

        private ProxyRegistrySnapshot ReadLocked()
        {
            if (!File.Exists(_stateJsonPath)) return new ProxyRegistrySnapshot();
            var json = File.ReadAllText(_stateJsonPath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<ProxyRegistrySnapshot>(json) ?? new ProxyRegistrySnapshot();
            return CloneSnapshot(parsed);
        }

        private void WriteLocked(ProxyRegistrySnapshot snapshot)
        {
            var json = JsonSerializer.Serialize(snapshot);
            FileUtils.WriteTextAtomic(_stateJsonPath, json);
        }

        private static ProxyRegistrySnapshot CloneSnapshot(ProxyRegistrySnapshot s) => new()
        {
            OwnedServer = s.OwnedServer,
            Enable = new() { Exists = s.Enable?.Exists ?? false, Value = s.Enable?.Value },
            Server = new() { Exists = s.Server?.Exists ?? false, Value = s.Server?.Value },
            Override = new() { Exists = s.Override?.Exists ?? false, Value = s.Override?.Value }
        };
    }

    private sealed class LoopbackMockClashApiServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts;
        private readonly Task _loopTask;
        private int _reloadCount;
        private string? _lastReloadPayload;

        public int Port { get; }
        public int ReloadCount => Volatile.Read(ref _reloadCount);
        public string? LastReloadPayload => Volatile.Read(ref _lastReloadPayload);

        public LoopbackMockClashApiServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _loopTask = Task.Run(RunLoopAsync);
        }

        private async Task RunLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }

                _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                try
                {
                    var headerMs = new MemoryStream(1024);
                    var buf = new byte[4096];
                    var headerEnd = -1;
                    while (headerMs.Length < 65536)
                    {
                        var n = await stream.ReadAsync(buf, _cts.Token);
                        if (n <= 0) break;
                        headerMs.Write(buf, 0, n);
                        var arr = headerMs.GetBuffer();
                        var len = (int)headerMs.Length;
                        var idx = arr.AsSpan(0, len).IndexOf("\r\n\r\n"u8);
                        if (idx >= 0) { headerEnd = idx + 4; break; }
                    }
                    if (headerEnd < 0) return;

                    var rawBytes = headerMs.GetBuffer();
                    var totalBuffered = (int)headerMs.Length;
                    var headerText = Encoding.ASCII.GetString(rawBytes, 0, headerEnd);
                    var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length == 0) return;

                    var firstLine = lines[0];
                    var contentLength = 0;
                    foreach (var line in lines.Skip(1))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(line["Content-Length:".Length..].Trim(), out var parsedLen) && parsedLen > 0)
                        {
                            contentLength = parsedLen;
                            break;
                        }
                    }

                    string? bodyText = null;
                    if (contentLength > 0)
                    {
                        var bodyMs = new MemoryStream(Math.Min(contentLength, 256 * 1024));
                        var already = totalBuffered - headerEnd;
                        if (already > 0) bodyMs.Write(rawBytes, headerEnd, Math.Min(already, contentLength));
                        while (bodyMs.Length < contentLength)
                        {
                            var toRead = (int)Math.Min(buf.Length, contentLength - bodyMs.Length);
                            var n = await stream.ReadAsync(buf.AsMemory(0, toRead), _cts.Token);
                            if (n <= 0) break;
                            bodyMs.Write(buf, 0, n);
                        }
                        bodyText = Encoding.UTF8.GetString(bodyMs.GetBuffer(), 0, (int)bodyMs.Length);
                    }

                    var parts = firstLine.Split(' ');
                    var method = parts.Length > 0 ? parts[0] : "GET";
                    var path = parts.Length > 1 ? parts[1] : "/";

                    int statusCode;
                    string statusText;
                    string responseBody;

                    if (method.Equals("PUT", StringComparison.OrdinalIgnoreCase) &&
                        path.StartsWith("/configs", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _reloadCount);
                        Volatile.Write(ref _lastReloadPayload, bodyText);
                        (statusCode, statusText, responseBody) = (204, "No Content", "");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.StartsWith("/configs", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"mode":"rule"}""");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.Contains("/delay?", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"delay":25}""");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.Equals("/proxies", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"proxies":{"DIRECT":{"name":"DIRECT","type":"Direct"}}}""");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.StartsWith("/proxies/", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"name":"Proxy","type":"Selector","now":"DIRECT","all":["DIRECT"]}""");
                    }
                    else if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                             path.StartsWith("/rules", StringComparison.Ordinal))
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", """{"rules":[{"type":"Match","payload":"","proxy":"DIRECT"}]}""");
                    }
                    else if (method.Equals("PUT", StringComparison.OrdinalIgnoreCase) ||
                             method.Equals("PATCH", StringComparison.OrdinalIgnoreCase) ||
                             method.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
                    {
                        (statusCode, statusText, responseBody) = (204, "No Content", "");
                    }
                    else
                    {
                        (statusCode, statusText, responseBody) = (200, "OK", "{}");
                    }

                    var bodyBytes = Encoding.UTF8.GetBytes(responseBody);
                    var headerBytes = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {statusCode} {statusText}\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(headerBytes, _cts.Token);
                    if (bodyBytes.Length > 0) await stream.WriteAsync(bodyBytes, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                    try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                    using var drainCts = new CancellationTokenSource(100);
                    try { while (await stream.ReadAsync(buf, drainCts.Token) > 0) { } } catch { }
                }
                catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { await _loopTask; } catch { }
            _cts.Dispose();
        }
    }

    private async Task<int> RunChildAndWaitForAbruptExitAsync(
        string scenario,
        string dataDir,
        string proxyStateFile,
        Dictionary<string, string>? extraEnv = null)
    {
        var exePath = Path.Combine(AppContext.BaseDirectory, "Dart.Tests.exe");
        var dllPath = Path.Combine(AppContext.BaseDirectory, "Dart.Tests.dll");
        var useExe = File.Exists(exePath);
        Assert.True(useExe || File.Exists(dllPath), $"Could not locate Dart.Tests executable in '{AppContext.BaseDirectory}'.");

        var psi = new ProcessStartInfo
        {
            FileName = useExe ? exePath : "dotnet",
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (!useExe)
        {
            psi.ArgumentList.Add("exec");
            psi.ArgumentList.Add(dllPath);
        }
        psi.ArgumentList.Add("-noLogo");
        psi.ArgumentList.Add("-noColor");
        psi.ArgumentList.Add("-parallelMode");
        psi.ArgumentList.Add("none");
        psi.ArgumentList.Add("-method");
        psi.ArgumentList.Add("Dart.Tests.BugAuditRegressionTests.AbruptExitChildProcessWorker_EntryPoint");

        foreach (var staleKey in new[]
        {
            EnvAbruptScenario, EnvAbruptDir, EnvAbruptProxyFile,
            EnvAbruptBackupFile, EnvAbruptPrevHash, EnvAbruptTargetHash,
            EnvAbruptCandidatePath, EnvAbruptCandidateJson, EnvAbruptJournalPath, EnvAbruptJournalJson
        })
        {
            psi.Environment.Remove(staleKey);
        }

        psi.Environment[EnvAbruptScenario] = scenario;
        psi.Environment[EnvAbruptDir] = Path.GetFullPath(dataDir);
        psi.Environment[EnvAbruptProxyFile] = Path.GetFullPath(proxyStateFile);
        if (extraEnv != null)
        {
            foreach (var (k, v) in extraEnv)
                psi.Environment[k] = v;
        }

        var child = new Process { StartInfo = psi };
        _spawnedProcesses.Add(child);
        Assert.True(child.Start(), $"Failed to start abrupt-exit child process for scenario '{scenario}'.");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var stdoutTask = child.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = child.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await child.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); } catch { }
            Assert.Fail($"Child process for scenario '{scenario}' did not terminate abruptly within 30s.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        Assert.True(child.HasExited);
        Assert.True(child.ExitCode != 0,
            $"Child process for scenario '{scenario}' exited gracefully (code 0) instead of abrupt Process.Kill.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        Assert.DoesNotContain("[FAIL]", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("TEST EXECUTION SUMMARY", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("Finished:", stdout, StringComparison.Ordinal);
        return child.ExitCode;
    }

    [Fact]
    public async Task AbruptExitChildProcessWorker_EntryPoint()
    {
        var scenario = Environment.GetEnvironmentVariable(EnvAbruptScenario);
        if (string.IsNullOrWhiteSpace(scenario)) return;

        // Clean up unused per-instance _tempDir before self-killing (Process.Kill bypasses Dispose).
        try { Directory.Delete(_tempDir, recursive: true); } catch { }

        var dataDir = Environment.GetEnvironmentVariable(EnvAbruptDir)
            ?? throw new InvalidOperationException($"Missing {EnvAbruptDir}.");
        var proxyFile = Environment.GetEnvironmentVariable(EnvAbruptProxyFile)
            ?? throw new InvalidOperationException($"Missing {EnvAbruptProxyFile}.");
        var emptyBinDir = Path.Combine(dataDir, "no-bin");
        var proxyBackend = new FileBackedSystemProxyBackend(proxyFile);

        switch (scenario)
        {
            case "s0_stage_prepared_and_kill":
                {
                    var candPath = Environment.GetEnvironmentVariable(EnvAbruptCandidatePath)
                        ?? throw new InvalidOperationException($"Missing {EnvAbruptCandidatePath}.");
                    var candJson = Environment.GetEnvironmentVariable(EnvAbruptCandidateJson)
                        ?? throw new InvalidOperationException($"Missing {EnvAbruptCandidateJson}.");
                    var jrnPath = Environment.GetEnvironmentVariable(EnvAbruptJournalPath)
                        ?? throw new InvalidOperationException($"Missing {EnvAbruptJournalPath}.");
                    var jrnJson = Environment.GetEnvironmentVariable(EnvAbruptJournalJson)
                        ?? throw new InvalidOperationException($"Missing {EnvAbruptJournalJson}.");
                    var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                    File.WriteAllText(candPath, candJson, utf8NoBom);
                    File.WriteAllText(jrnPath, jrnJson, utf8NoBom);
                    Process.GetCurrentProcess().Kill();
                    throw new InvalidOperationException("Expected abrupt kill in s0_stage_prepared_and_kill.");
                }
            case "s1a_after_source_mutated":
                {
                    var store = new AppStore(dataDir);
                    store.ApplyQuickLocalRule(
                        "domain_suffix",
                        "hop.example.org",
                        "reject",
                        isEn: true,
                        afterSourceMutatedHookForTest: () => Process.GetCurrentProcess().Kill());
                    throw new InvalidOperationException("Expected abrupt kill in afterSourceMutatedHookForTest.");
                }
            case "s1a_before_persist_index":
                {
                    var store = new AppStore(dataDir);
                    store.BeforePersistIndexHookForTest = () => Process.GetCurrentProcess().Kill();
                    store.ApplyQuickLocalRule("domain_suffix", "hop.example.org", "reject", isEn: true);
                    throw new InvalidOperationException("Expected abrupt kill in BeforePersistIndexHookForTest.");
                }
            case "s1b_after_persist_before_reload":
                {
                    var store = new AppStore(dataDir);
                    var result = store.ApplyQuickLocalRule("domain_suffix", "hop.example.org", "reject", isEn: true);
                    if (!result.Plan.Changed)
                        throw new InvalidOperationException("Quick local rule migration unexpectedly produced no change.");
                    Process.GetCurrentProcess().Kill();
                    return;
                }
            case "s2a_backup_partial_before_commit":
                {
                    var backupFile = Environment.GetEnvironmentVariable(EnvAbruptBackupFile)
                        ?? throw new InvalidOperationException($"Missing {EnvAbruptBackupFile}.");
                    var prevHash = Environment.GetEnvironmentVariable(EnvAbruptPrevHash);
                    var targetHash = Environment.GetEnvironmentVariable(EnvAbruptTargetHash);
                    var ctrl = new DartController(dataDir, emptyBinDir, proxyBackend);
                    ctrl.Transactions.Begin(
                        operationType: "RestoreBackup",
                        resourceId: "sub-new",
                        previousValue: "sub-old",
                        targetValue: "sub-new",
                        phase: "ApplyingExternal",
                        previousRevision: prevHash,
                        targetRevision: targetHash,
                        requiresActiveProfile: true);
                    File.WriteAllText(
                        Path.Combine(ctrl.Store.ProfilesDirectory, "sub-new-partial.json.tmp-abrupt"),
                        """{"partial":true}""");
                    var sel = ctrl.Backups.SelectBackupFile(backupFile);
                    ctrl.Store.BeforePersistIndexHookForTest = () => Process.GetCurrentProcess().Kill();
                    ctrl.Backups.CommitPreparedRestore(ctrl.Backups.PrepareRestore(sel.Token));
                    throw new InvalidOperationException("Expected abrupt kill before CommitIndexLocked during backup restore.");
                }
            case "s2b_backup_committed_recovery_required":
                {
                    var backupFile = Environment.GetEnvironmentVariable(EnvAbruptBackupFile)
                        ?? throw new InvalidOperationException($"Missing {EnvAbruptBackupFile}.");
                    var prevHash = Environment.GetEnvironmentVariable(EnvAbruptPrevHash);
                    var targetHash = Environment.GetEnvironmentVariable(EnvAbruptTargetHash);
                    var ctrl = new DartController(dataDir, emptyBinDir, proxyBackend);
                    var tx = ctrl.Transactions.Begin(
                        operationType: "RestoreBackup",
                        resourceId: "sub-new",
                        previousValue: "sub-old",
                        targetValue: "sub-new",
                        phase: "ApplyingExternal",
                        previousRevision: prevHash,
                        targetRevision: targetHash,
                        requiresActiveProfile: true);
                    var sel = ctrl.Backups.SelectBackupFile(backupFile);
                    ctrl.Backups.CommitPreparedRestore(ctrl.Backups.PrepareRestore(sel.Token));
                    ctrl.Transactions.UpdatePhase(tx.TransactionId, "CommittedIndex");
                    ctrl.Transactions.MarkRecoveryRequired(tx.TransactionId, "Post-restore core start failed before kernel verification.");
                    Process.GetCurrentProcess().Kill();
                    return;
                }
            case "s3_data_committed_kernel_not_applied":
                {
                    var ctrl = new DartController(dataDir, emptyBinDir, proxyBackend);
                    ctrl.Store.SaveCustomNode(new CustomNodeRecord
                    {
                        Id = "cn-abrupt-3",
                        Enabled = true,
                        Node = new ProxyNode
                        {
                            Name = "Custom-Abrupt-3",
                            Type = "socks5",
                            Server = "127.0.0.1",
                            Port = 1083
                        }
                    });
                    var qr = ctrl.Store.ApplyQuickLocalRule("domain_suffix", "pending-apply.example.org", "direct", isEn: true);
                    if (!qr.Plan.Changed)
                        throw new InvalidOperationException("Expected quick rule change in Scenario 3.");
                    Process.GetCurrentProcess().Kill();
                    return;
                }
            case "s4a_owned_proxy_kill":
                {
                    var ctrl = new DartController(dataDir, emptyBinDir, proxyBackend);
                    var enabled = await ctrl.SystemProxy.EnableOwnedProxyAsync(17890);
                    if (!enabled)
                        throw new InvalidOperationException("EnableOwnedProxyAsync(17890) failed.");
                    Process.GetCurrentProcess().Kill();
                    return;
                }
            case "s4b_switch_tun_kill":
                {
                    var ctrl = new DartController(dataDir, emptyBinDir, proxyBackend);
                    var enabled = await ctrl.SystemProxy.EnableOwnedProxyAsync(17891);
                    if (!enabled)
                        throw new InvalidOperationException("EnableOwnedProxyAsync(17891) failed.");
                    ctrl.Transactions.Begin(
                        operationType: "SwitchTunMode",
                        resourceId: null,
                        previousValue: "false",
                        targetValue: "true",
                        phase: "ApplyingExternal",
                        requiresActiveProfile: true);
                    ctrl.Store.UpdateSettings(s => s.EnableTun = true);
                    Process.GetCurrentProcess().Kill();
                    return;
                }
            case "s5_kill_mid_rollback":
                {
                    var prevHash = Environment.GetEnvironmentVariable(EnvAbruptPrevHash);
                    var targetHash = Environment.GetEnvironmentVariable(EnvAbruptTargetHash);
                    var ctrl = new DartController(dataDir, emptyBinDir, proxyBackend);
                    ctrl.Store.CommitProfileActivation("sub-b", clearIncompatibleOverride: false);
                    ctrl.Transactions.Begin(
                        operationType: "ActivateProfile",
                        resourceId: "sub-b",
                        previousValue: "sub-a",
                        targetValue: "sub-b",
                        phase: "RollingBack",
                        previousRevision: prevHash,
                        targetRevision: targetHash,
                        requiresActiveProfile: true);
                    Process.GetCurrentProcess().Kill();
                    return;
                }
            case "s5_kill_during_reconcile_rollback":
                {
                    var ctrl = new DartController(dataDir, emptyBinDir, proxyBackend);
                    ctrl.Store.BeforePersistIndexHookForTest = () => Process.GetCurrentProcess().Kill();
                    await ctrl.ReconcileStartupConsistencyAsync();
                    throw new InvalidOperationException("Expected abrupt kill in BeforePersistIndexHookForTest during rollback.");
                }
            default:
                throw new InvalidOperationException($"Unknown abrupt-exit scenario '{scenario}'.");
        }
    }

    [Fact]
    public async Task AbruptExit_01_RuleMigration_BeforeAndAfterWrite()
    {
        static long SeedDirectRuleStore(string dir)
        {
            Directory.CreateDirectory(dir);
            var store = new AppStore(dir);
            store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "quick-domain_suffix-direct",
                Name = "Quick Direct Domains",
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = "direct",
                Values = ["hop.example.org", "keep.example.org"],
                Enabled = true
            });
            return store.LocalRulesRevision;
        }

        var rows = new List<AbruptExitSummaryRow>();

        // 1a-i: Kill inside afterSourceMutatedHookForTest (source mutated in memory, before atomic persist)
        {
            var dir = Path.Combine(_tempDir, "abrupt-01a-after-src");
            var proxyFile = Path.Combine(_tempDir, "abrupt-01a-after-src-proxy.json");
            var emptyBin = Path.Combine(dir, "no-bin");
            var r0 = SeedDirectRuleStore(dir);
            var proxy = new FileBackedSystemProxyBackend(proxyFile);

            var exitCode = await RunChildAndWaitForAbruptExitAsync("s1a_after_source_mutated", dir, proxyFile);
            var jBefore = FormatJournalState(new TransactionJournal(dir).ListPending());

            string jR1, sR1;
            using (var ctrl1 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl1.ReconcileStartupConsistencyAsync();
                Assert.Equal(r0, ctrl1.Store.LocalRulesRevision);
                var rules1 = ctrl1.Store.ListLocalRules();
                var direct1 = Assert.Single(rules1, static r => r.Enabled && r.Target == "direct");
                Assert.Contains("hop.example.org", direct1.Values);
                Assert.Contains("keep.example.org", direct1.Values);
                Assert.DoesNotContain(rules1, static r => r.Target == "reject");
                Assert.Empty(ctrl1.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl1.ConsistencyState);
                jR1 = FormatJournalState(ctrl1.Transactions.ListPending());
                sR1 = ctrl1.ConsistencyState.ToString();
            }

            string jR2, sR2;
            using (var ctrl2 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl2.ReconcileStartupConsistencyAsync();
                Assert.Equal(r0, ctrl2.Store.LocalRulesRevision);
                var rules2 = ctrl2.Store.ListLocalRules();
                var direct2 = Assert.Single(rules2, static r => r.Enabled && r.Target == "direct");
                Assert.Contains("hop.example.org", direct2.Values);
                Assert.Contains("keep.example.org", direct2.Values);
                Assert.DoesNotContain(rules2, static r => r.Target == "reject");
                Assert.Empty(ctrl2.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl2.ConsistencyState);
                jR2 = FormatJournalState(ctrl2.Transactions.ListPending());
                sR2 = ctrl2.ConsistencyState.ToString();
            }

            rows.Add(new(
                "01a-i RuleMigration",
                $"Process.Kill in afterSourceMutatedHook (exit={exitCode})",
                $"Rev={r0} direct=[hop,keep]",
                $"{jBefore} -> {jR1} -> {jR2}",
                $"{sR1} -> {sR2}",
                $"PASS (Rev={r0}, 0 loss)"));
        }

        // 1a-ii: Kill inside BeforePersistIndexHookForTest (serialized in memory, right before atomic write)
        {
            var dir = Path.Combine(_tempDir, "abrupt-01a-before-persist");
            var proxyFile = Path.Combine(_tempDir, "abrupt-01a-before-persist-proxy.json");
            var emptyBin = Path.Combine(dir, "no-bin");
            var r0 = SeedDirectRuleStore(dir);
            var proxy = new FileBackedSystemProxyBackend(proxyFile);

            var exitCode = await RunChildAndWaitForAbruptExitAsync("s1a_before_persist_index", dir, proxyFile);
            var jBefore = FormatJournalState(new TransactionJournal(dir).ListPending());

            string jR1, sR1;
            using (var ctrl1 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl1.ReconcileStartupConsistencyAsync();
                Assert.Equal(r0, ctrl1.Store.LocalRulesRevision);
                var rules1 = ctrl1.Store.ListLocalRules();
                var direct1 = Assert.Single(rules1, static r => r.Enabled && r.Target == "direct");
                Assert.Contains("hop.example.org", direct1.Values);
                Assert.Contains("keep.example.org", direct1.Values);
                Assert.DoesNotContain(rules1, static r => r.Target == "reject");
                Assert.Empty(ctrl1.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl1.ConsistencyState);
                jR1 = FormatJournalState(ctrl1.Transactions.ListPending());
                sR1 = ctrl1.ConsistencyState.ToString();
            }

            string jR2, sR2;
            using (var ctrl2 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl2.ReconcileStartupConsistencyAsync();
                Assert.Equal(r0, ctrl2.Store.LocalRulesRevision);
                var rules2 = ctrl2.Store.ListLocalRules();
                var direct2 = Assert.Single(rules2, static r => r.Enabled && r.Target == "direct");
                Assert.Contains("hop.example.org", direct2.Values);
                Assert.Contains("keep.example.org", direct2.Values);
                Assert.DoesNotContain(rules2, static r => r.Target == "reject");
                Assert.Empty(ctrl2.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl2.ConsistencyState);
                jR2 = FormatJournalState(ctrl2.Transactions.ListPending());
                sR2 = ctrl2.ConsistencyState.ToString();
            }

            rows.Add(new(
                "01a-ii RuleMigration",
                $"Process.Kill in BeforePersistIndexHook (exit={exitCode})",
                $"Rev={r0} direct=[hop,keep]",
                $"{jBefore} -> {jR1} -> {jR2}",
                $"{sR1} -> {sR2}",
                $"PASS (Rev={r0}, 0 loss)"));
        }

        // 1b: Kill immediately AFTER atomic persist, before any kernel reload
        {
            var dir = Path.Combine(_tempDir, "abrupt-01b-after-persist");
            var proxyFile = Path.Combine(_tempDir, "abrupt-01b-after-persist-proxy.json");
            var emptyBin = Path.Combine(dir, "no-bin");
            var r0 = SeedDirectRuleStore(dir);
            var proxy = new FileBackedSystemProxyBackend(proxyFile);

            var exitCode = await RunChildAndWaitForAbruptExitAsync("s1b_after_persist_before_reload", dir, proxyFile);
            var jBefore = FormatJournalState(new TransactionJournal(dir).ListPending());

            string jR1, sR1;
            using (var ctrl1 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl1.ReconcileStartupConsistencyAsync();
                Assert.Equal(r0 + 1, ctrl1.Store.LocalRulesRevision);
                var rules1 = ctrl1.Store.ListLocalRules();
                var direct1 = Assert.Single(rules1, static r => r.Enabled && r.Target == "direct");
                var reject1 = Assert.Single(rules1, static r => r.Enabled && r.Target == "reject");
                Assert.Equal(["keep.example.org"], direct1.Values);
                Assert.Equal(["hop.example.org"], reject1.Values);
                var lines1 = LocalRulesEngine.BuildRuleLines(rules1);
                Assert.Contains("DOMAIN-SUFFIX,hop.example.org,REJECT", lines1);
                Assert.Contains("DOMAIN-SUFFIX,keep.example.org,DIRECT", lines1);
                Assert.DoesNotContain("DOMAIN-SUFFIX,hop.example.org,DIRECT", lines1);
                Assert.Empty(ctrl1.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl1.ConsistencyState);
                jR1 = FormatJournalState(ctrl1.Transactions.ListPending());
                sR1 = ctrl1.ConsistencyState.ToString();
            }

            string jR2, sR2;
            using (var ctrl2 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl2.ReconcileStartupConsistencyAsync();
                Assert.Equal(r0 + 1, ctrl2.Store.LocalRulesRevision);
                var rules2 = ctrl2.Store.ListLocalRules();
                var direct2 = Assert.Single(rules2, static r => r.Enabled && r.Target == "direct");
                var reject2 = Assert.Single(rules2, static r => r.Enabled && r.Target == "reject");
                Assert.Equal(["keep.example.org"], direct2.Values);
                Assert.Equal(["hop.example.org"], reject2.Values);
                Assert.Empty(ctrl2.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl2.ConsistencyState);
                jR2 = FormatJournalState(ctrl2.Transactions.ListPending());
                sR2 = ctrl2.ConsistencyState.ToString();
            }

            rows.Add(new(
                "01b RuleMigration",
                $"Process.Kill after atomic persist before reload (exit={exitCode})",
                $"Rev={r0}->{r0 + 1} hop->reject",
                $"{jBefore} -> {jR1} -> {jR2}",
                $"{sR1} -> {sR2}",
                $"PASS (Rev={r0 + 1}, idempotent)"));
        }

        LogAbruptExitSummary([.. rows]);
    }

    [Fact]
    public async Task AbruptExit_02_BackupRestore_PartialFilesAndUnconfirmedCore()
    {
        // Build a valid backup file containing sub-new (hash H_new)
        var backupStageDir = Path.Combine(_tempDir, "abrupt-02-backup-stage");
        Directory.CreateDirectory(backupStageDir);
        var stageStore = new AppStore(backupStageDir);
        var subNewSeed = stageStore.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-new",
            Name = "Backup Target Profile",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "New-HK-01", Type = "socks5", Server = "127.0.0.1", Port = 1091 }],
            Raw = "proxies:\n  - { name: New-HK-01, type: socks5, server: 127.0.0.1, port: 1091 }\n"
        }, makeActiveIfNone: true);
        var hNew = subNewSeed.ConfigHash;
        var backupPath = Path.Combine(_tempDir, "abrupt-02-valid-backup.json");
        new BackupService(stageStore, new ProfileHistoryStore(backupStageDir)).ExportBackup(backupPath);

        static string SeedBaselineOld(string dir)
        {
            Directory.CreateDirectory(dir);
            var store = new AppStore(dir);
            store.UpdateSettings(s => s.Language = "en");
            var subOld = store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-old",
                Name = "Baseline Old Profile",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Old-JP-01", Type = "socks5", Server = "127.0.0.1", Port = 1090 }],
                Raw = "proxies:\n  - { name: Old-JP-01, type: socks5, server: 127.0.0.1, port: 1090 }\n"
            }, makeActiveIfNone: true);
            return subOld.ConfigHash;
        }

        var rows = new List<AbruptExitSummaryRow>();

        // 2a: Killed after staging partial files & .tmp-abrupt, before CommitIndexLocked
        {
            var dir = Path.Combine(_tempDir, "abrupt-02a-partial");
            var proxyFile = Path.Combine(_tempDir, "abrupt-02a-proxy.json");
            var emptyBin = Path.Combine(dir, "no-bin");
            var hOld = SeedBaselineOld(dir);
            var proxy = new FileBackedSystemProxyBackend(proxyFile);

            var exitCode = await RunChildAndWaitForAbruptExitAsync(
                "s2a_backup_partial_before_commit",
                dir,
                proxyFile,
                new Dictionary<string, string>
                {
                    [EnvAbruptBackupFile] = backupPath,
                    [EnvAbruptPrevHash] = hOld,
                    [EnvAbruptTargetHash] = hNew
                });

            var pendingBefore = new TransactionJournal(dir).ListPending();
            var recBefore = Assert.Single(pendingBefore);
            Assert.Equal("RestoreBackup", recBefore.OperationType);
            Assert.Equal("ApplyingExternal", recBefore.Phase);
            var jBefore = FormatJournalState(pendingBefore);

            var profilesDir = Path.Combine(dir, "profiles");
            Assert.Contains(Directory.GetFiles(profilesDir), static f => f.Contains(".tmp-abrupt", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(Directory.GetFiles(profilesDir), static f => Path.GetFileName(f).StartsWith("sub-new", StringComparison.OrdinalIgnoreCase));

            string jR1, sR1;
            using (var ctrl1 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl1.ReconcileStartupConsistencyAsync();
                Assert.Equal("sub-old", ctrl1.Store.ActiveSubId);
                Assert.Equal(hOld, ctrl1.Store.GetSubscriptionMetadata("sub-old")?.ConfigHash);
                Assert.Equal("Old-JP-01", Assert.Single(ctrl1.Store.GetSubscription("sub-old")!.Nodes).Name);
                Assert.DoesNotContain(Directory.GetFiles(profilesDir), static f => f.Contains(".tmp-abrupt", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(Directory.GetFiles(profilesDir), static f => Path.GetFileName(f).StartsWith("sub-new", StringComparison.OrdinalIgnoreCase));
                Assert.Empty(ctrl1.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl1.ConsistencyState);
                jR1 = FormatJournalState(ctrl1.Transactions.ListPending());
                sR1 = ctrl1.ConsistencyState.ToString();
            }

            string jR2, sR2;
            using (var ctrl2 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl2.ReconcileStartupConsistencyAsync();
                Assert.Equal("sub-old", ctrl2.Store.ActiveSubId);
                Assert.Equal(hOld, ctrl2.Store.GetSubscriptionMetadata("sub-old")?.ConfigHash);
                Assert.Empty(ctrl2.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl2.ConsistencyState);
                jR2 = FormatJournalState(ctrl2.Transactions.ListPending());
                sR2 = ctrl2.ConsistencyState.ToString();
            }

            rows.Add(new(
                "02a BackupRestore",
                $"Process.Kill after partial stage before CommitIndex (exit={exitCode})",
                $"Active=sub-old ({hOld[..8]})",
                $"{jBefore} -> {jR1} -> {jR2}",
                $"{sR1} -> {sR2}",
                "PASS (sub-old intact, temp+orphans cleaned)"));
        }

        // 2b: Killed after CommittedIndex / RecoveryRequired before kernel verified -> preserved across R1 & R2 -> verified recovery clears journal
        {
            var dir = Path.Combine(_tempDir, "abrupt-02b-unconfirmed");
            var proxyFile = Path.Combine(_tempDir, "abrupt-02b-proxy.json");
            var emptyBin = Path.Combine(dir, "no-bin");
            var hOld = SeedBaselineOld(dir);
            var proxy = new FileBackedSystemProxyBackend(proxyFile);

            var exitCode = await RunChildAndWaitForAbruptExitAsync(
                "s2b_backup_committed_recovery_required",
                dir,
                proxyFile,
                new Dictionary<string, string>
                {
                    [EnvAbruptBackupFile] = backupPath,
                    [EnvAbruptPrevHash] = hOld,
                    [EnvAbruptTargetHash] = hNew
                });

            var pendingBefore = new TransactionJournal(dir).ListPending();
            var recBefore = Assert.Single(pendingBefore);
            Assert.Equal("RestoreBackup", recBefore.OperationType);
            Assert.Equal("RecoveryRequired", recBefore.Phase);
            var jBefore = FormatJournalState(pendingBefore);

            string jR1, sR1;
            using (var ctrl1 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl1.ReconcileStartupConsistencyAsync();
                Assert.Equal("sub-new", ctrl1.Store.ActiveSubId);
                Assert.Equal(hNew, ctrl1.Store.GetSubscriptionMetadata("sub-new")?.ConfigHash);
                var rec1 = Assert.Single(ctrl1.Transactions.ListPending());
                Assert.Equal("RestoreBackup", rec1.OperationType);
                Assert.Equal("RecoveryRequired", rec1.Phase);
                Assert.Equal(0, rec1.RetryCount);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl1.ConsistencyState);
                jR1 = FormatJournalState(ctrl1.Transactions.ListPending());
                sR1 = ctrl1.ConsistencyState.ToString();
            }

            string jR2, sR2;
            await using var mockApi = new LoopbackMockClashApiServer();
            using (var ctrl2 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl2.ReconcileStartupConsistencyAsync();
                Assert.Equal("sub-new", ctrl2.Store.ActiveSubId);
                var rec2 = Assert.Single(ctrl2.Transactions.ListPending());
                Assert.Equal("RestoreBackup", rec2.OperationType);
                Assert.Equal("RecoveryRequired", rec2.Phase);
                Assert.Equal(0, rec2.RetryCount);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl2.ConsistencyState);
                jR2 = FormatJournalState(ctrl2.Transactions.ListPending());
                sR2 = ctrl2.ConsistencyState.ToString();

                // Verify recovery against loopback mock Clash API -> journal completes & ConsistencyState becomes Synced
                ctrl2.AttachMockRunningCoreForTest(mockApi.Port, initTopology: true, markApplied: false);
                Assert.Single(ctrl2.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl2.ConsistencyState);

                using var retryCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await ctrl2.RetryApplyPendingConfigAsync(retryCts.Token);
                Assert.True(mockApi.ReloadCount >= 1);
                Assert.Empty(ctrl2.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl2.ConsistencyState);
                Assert.Equal(ctrl2.DesiredConfigVersion, ctrl2.AppliedConfigVersion);
                Assert.False(ctrl2.HasUnappliedChanges);
                await ctrl2.ShutdownAsync();
            }

            // Post-recovery boot confirms journal stays empty and Synced
            using (var ctrlPost = new DartController(dir, emptyBin, proxy))
            {
                await ctrlPost.ReconcileStartupConsistencyAsync();
                Assert.Equal("sub-new", ctrlPost.Store.ActiveSubId);
                Assert.Empty(ctrlPost.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrlPost.ConsistencyState);
            }

            rows.Add(new(
                "02b BackupRestore",
                $"Process.Kill after CommittedIndex+RecoveryRequired (exit={exitCode})",
                $"Active=sub-new ({hNew[..8]})",
                $"{jBefore} -> {jR1} -> {jR2} -> retry:empty",
                $"{sR1} -> {sR2} -> retry:Synced",
                "PASS (preserved R1+R2, verified retry cleared)"));
        }

        LogAbruptExitSummary([.. rows]);
    }

    [Fact]
    public async Task AbruptExit_03_DataCommitted_KernelNotYetApplied()
    {
        var dir = Path.Combine(_tempDir, "abrupt-03-committed-unapplied");
        var proxyFile = Path.Combine(_tempDir, "abrupt-03-proxy.json");
        var emptyBin = Path.Combine(dir, "no-bin");
        Directory.CreateDirectory(dir);

        var (mixedPort, apiPort) = AllocateTwoFreePorts();
        var dummyNodePort = AllocateTwoFreePorts().PortA;
        var seedStore = new AppStore(dir);
        seedStore.UpdateSettings(s =>
        {
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiPort;
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.BlockQuic = false;
            s.UseBuiltinRules = false;
            s.Language = "en";
        });
        seedStore.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-03",
            Name = "Scenario 3 Profile",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Base-S3-Node", Type = "socks5", Server = "127.0.0.1", Port = dummyNodePort }]
        }, makeActiveIfNone: true);
        seedStore.LastRunning = true;

        var proxy = new FileBackedSystemProxyBackend(proxyFile);
        var exitCode = await RunChildAndWaitForAbruptExitAsync("s3_data_committed_kernel_not_applied", dir, proxyFile);
        var jBefore = FormatJournalState(new TransactionJournal(dir).ListPending());

        // Restart #1: persisted custom node & quick rule exist with Desired >= 1 and Applied == 0; RetryApplyPendingConfigAsync reconciles to Synced
        var bundledBin = FindBundledBinDirectory();
        var useRealFletch = !string.IsNullOrEmpty(bundledBin) &&
            File.Exists(Path.Combine(bundledBin, "fletch", AppConstants.FletchBinaryName));

        string jR1, sR1, applyMode;
        long desiredBeforeRetry, appliedAfterRetry;
        using (var ctrl1 = new DartController(dir, useRealFletch ? bundledBin : emptyBin, proxy))
        {
            await ctrl1.ReconcileStartupConsistencyAsync();
            Assert.True(ctrl1.Store.LastRunning);
            var persistedCustom = ctrl1.Store.GetCustomNode("cn-abrupt-3");
            Assert.NotNull(persistedCustom);
            Assert.Equal("Custom-Abrupt-3", persistedCustom!.Node.Name);
            var persistedRule = Assert.Single(ctrl1.Store.ListLocalRules(),
                static r => r.Enabled && r.Target == "direct" && r.Values.Contains("pending-apply.example.org"));
            Assert.NotNull(persistedRule);

            desiredBeforeRetry = ctrl1.DesiredConfigVersion;
            Assert.True(desiredBeforeRetry >= 1);
            Assert.Equal(0, ctrl1.AppliedConfigVersion);

            using var applyCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            try
            {
                if (useRealFletch)
                {
                    applyMode = "real-fletch";
                    await ctrl1.RetryApplyPendingConfigAsync(applyCts.Token);
                    Assert.True(ctrl1.Core.IsRunning);
                    var liveProxies = await ctrl1.Api.GetAllProxyStatesAsync(applyCts.Token);
                    Assert.NotNull(liveProxies);
                    Assert.True(liveProxies!.ContainsKey("Custom-Abrupt-3"),
                        "Live Fletch kernel should contain Custom-Abrupt-3 after RetryApplyPendingConfigAsync.");
                    var liveRules = await ctrl1.Api.GetLiveRulesAsync(applyCts.Token);
                    Assert.Contains(liveRules, static r =>
                        string.Equals(r.Payload, "pending-apply.example.org", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(r.Proxy, "DIRECT", StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    applyMode = "mock-api";
                    await using var mockApi = new LoopbackMockClashApiServer();
                    ctrl1.AttachMockRunningCoreForTest(mockApi.Port, initTopology: true, markApplied: false);
                    Assert.Equal(0, ctrl1.AppliedConfigVersion);
                    await ctrl1.RetryApplyPendingConfigAsync(applyCts.Token);
                    Assert.True(mockApi.ReloadCount >= 1);
                }

                appliedAfterRetry = ctrl1.AppliedConfigVersion;
                Assert.Equal(ctrl1.DesiredConfigVersion, appliedAfterRetry);
                Assert.False(ctrl1.HasUnappliedChanges);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl1.ConsistencyState);
                jR1 = FormatJournalState(ctrl1.Transactions.ListPending());
                sR1 = ctrl1.ConsistencyState.ToString();
            }
            finally
            {
                await ctrl1.ShutdownAsync();
            }
        }

        // Restart #2: persisted custom node & quick rule remain intact, idempotent Synced
        string jR2, sR2;
        using (var ctrl2 = new DartController(dir, emptyBin, proxy))
        {
            await ctrl2.ReconcileStartupConsistencyAsync();
            Assert.NotNull(ctrl2.Store.GetCustomNode("cn-abrupt-3"));
            Assert.Contains(ctrl2.Store.ListLocalRules(),
                static r => r.Enabled && r.Target == "direct" && r.Values.Contains("pending-apply.example.org"));
            Assert.Empty(ctrl2.Transactions.ListPending());
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl2.ConsistencyState);
            jR2 = FormatJournalState(ctrl2.Transactions.ListPending());
            sR2 = ctrl2.ConsistencyState.ToString();
        }

        LogAbruptExitSummary(new AbruptExitSummaryRow(
            "03 DataCommitted",
            $"Process.Kill after SaveCustomNode+QuickRule before reload (exit={exitCode})",
            $"Active=sub-03 LastRun=true D={desiredBeforeRetry}/A=0",
            $"{jBefore} -> {jR1} -> {jR2}",
            $"{sR1} -> {sR2}",
            $"PASS ({applyMode}, A==D=={appliedAfterRetry})"));
    }

    [Fact]
    public async Task AbruptExit_04_KernelCrash_SysProxyAndTunSwitchInterrupted()
    {
        static ProxyRegistrySnapshot MakeUserOriginalProxy() => new()
        {
            Enable = new() { Exists = true, Value = "1" },
            Server = new() { Exists = true, Value = "10.0.0.5:8080" },
            Override = new() { Exists = true, Value = "<local>" }
        };

        var rows = new List<AbruptExitSummaryRow>();

        // 4a: Dart-owned system proxy residual healed on R1 + user third-party proxy protected on R2
        {
            var dir = Path.Combine(_tempDir, "abrupt-04a-sysproxy");
            var proxyFile = Path.Combine(_tempDir, "abrupt-04a-proxy.json");
            var emptyBin = Path.Combine(dir, "no-bin");
            Directory.CreateDirectory(dir);
            var proxy = new FileBackedSystemProxyBackend(proxyFile, MakeUserOriginalProxy());

            var exitCode = await RunChildAndWaitForAbruptExitAsync("s4a_owned_proxy_kill", dir, proxyFile);
            var jBefore = FormatJournalState(new TransactionJournal(dir).ListPending());

            var preRestartSnap = proxy.ReadSnapshot();
            Assert.Equal("1", preRestartSnap.Enable.Value);
            Assert.Equal("127.0.0.1:17890", preRestartSnap.Server.Value);
            Assert.Equal("127.0.0.1:17890", new AppStore(dir).GetSystemProxyOwnership().Server);

            string jR1, sR1;
            using (var ctrl1 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl1.ReconcileStartupConsistencyAsync();
                var healed = proxy.ReadSnapshot();
                Assert.Equal("1", healed.Enable.Value);
                Assert.Equal("10.0.0.5:8080", healed.Server.Value);
                Assert.Equal("<local>", healed.Override.Value);
                Assert.Null(ctrl1.Store.GetSystemProxyOwnership().Server);
                Assert.False(ctrl1.SystemProxy.HasPendingUnrestoredOwnership);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl1.ConsistencyState);
                jR1 = FormatJournalState(ctrl1.Transactions.ListPending());
                sR1 = ctrl1.ConsistencyState.ToString();
            }

            // Simulate user/third-party setting a new proxy 127.0.0.1:9999 before Restart #2
            proxy.ApplyProxy("127.0.0.1:9999", "*.custom;<local>");

            string jR2, sR2;
            using (var ctrl2 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl2.ReconcileStartupConsistencyAsync();
                var afterR2 = proxy.ReadSnapshot();
                Assert.Equal("1", afterR2.Enable.Value);
                Assert.Equal("127.0.0.1:9999", afterR2.Server.Value);
                Assert.Equal("*.custom;<local>", afterR2.Override.Value);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl2.ConsistencyState);
                jR2 = FormatJournalState(ctrl2.Transactions.ListPending());
                sR2 = ctrl2.ConsistencyState.ToString();
            }

            rows.Add(new(
                "04a SysProxyCrash",
                $"Process.Kill with owned proxy 127.0.0.1:17890 (exit={exitCode})",
                "Owned=127.0.0.1:17890 Restore=10.0.0.5:8080",
                $"{jBefore} -> {jR1} -> {jR2}",
                $"{sR1} -> {sR2}",
                "PASS (healed 10.0.0.5:8080, 127.0.0.1:9999 preserved)"));
        }

        // 4b: Killed mid SwitchTunMode + real isolated fletch.exe abrupt kill
        {
            var dir = Path.Combine(_tempDir, "abrupt-04b-tun-switch");
            var proxyFile = Path.Combine(_tempDir, "abrupt-04b-proxy.json");
            var emptyBin = Path.Combine(dir, "no-bin");
            Directory.CreateDirectory(dir);
            var seedStore = new AppStore(dir);
            seedStore.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-04b",
                Name = "TUN Switch Profile",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Node-4B", Type = "socks5", Server = "127.0.0.1", Port = 1094 }]
            }, makeActiveIfNone: true);
            var proxy = new FileBackedSystemProxyBackend(proxyFile, MakeUserOriginalProxy());

            var exitCode = await RunChildAndWaitForAbruptExitAsync("s4b_switch_tun_kill", dir, proxyFile);
            var pendingBefore = new TransactionJournal(dir).ListPending();
            var recBefore = Assert.Single(pendingBefore);
            Assert.Equal("SwitchTunMode", recBefore.OperationType);
            Assert.Equal("ApplyingExternal", recBefore.Phase);
            var jBefore = FormatJournalState(pendingBefore);
            Assert.Equal("127.0.0.1:17891", proxy.ReadSnapshot().Server.Value);

            string jR1, sR1;
            using (var ctrl1 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl1.ReconcileStartupConsistencyAsync();
                Assert.Equal("10.0.0.5:8080", proxy.ReadSnapshot().Server.Value);
                Assert.Null(ctrl1.Store.GetSystemProxyOwnership().Server);
                Assert.Empty(ctrl1.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl1.ConsistencyState);
                jR1 = FormatJournalState(ctrl1.Transactions.ListPending());
                sR1 = ctrl1.ConsistencyState.ToString();
            }

            string jR2, sR2;
            using (var ctrl2 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl2.ReconcileStartupConsistencyAsync();
                Assert.Equal("10.0.0.5:8080", proxy.ReadSnapshot().Server.Value);
                Assert.Empty(ctrl2.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl2.ConsistencyState);
                jR2 = FormatJournalState(ctrl2.Transactions.ListPending());
                sR2 = ctrl2.ConsistencyState.ToString();
            }

            var liveCoreNote = "fletch-absent";
            var bundledBin = FindBundledBinDirectory();
            if (!string.IsNullOrEmpty(bundledBin) &&
                File.Exists(Path.Combine(bundledBin, "fletch", AppConstants.FletchBinaryName)))
            {
                var liveDir = Path.Combine(_tempDir, "abrupt-04b-live-core");
                var liveProxyFile = Path.Combine(_tempDir, "abrupt-04b-live-proxy.json");
                Directory.CreateDirectory(liveDir);
                var liveProxy = new FileBackedSystemProxyBackend(liveProxyFile, MakeUserOriginalProxy());
                var (mixedPort, apiPort) = AllocateTwoFreePorts();
                var dummyPort = AllocateTwoFreePorts().PortA;

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                using var ctrlLive = new DartController(liveDir, bundledBin, liveProxy);
                ctrlLive.Store.UpdateSettings(s =>
                {
                    s.MixedPort = mixedPort;
                    s.ClashApiPort = apiPort;
                    s.EnableTun = false;
                    s.AutoSetSystemProxy = true;
                    s.BlockQuic = false;
                    s.UseBuiltinRules = false;
                    s.Language = "en";
                });
                ctrlLive.Store.SaveSubscription(new HydratedSubscription
                {
                    Id = "sub-live-kill",
                    Name = "Live Core Kill Profile",
                    Format = "clash",
                    Nodes = [new ProxyNode { Name = "Live-Kill-Node", Type = "socks5", Server = "127.0.0.1", Port = dummyPort }]
                }, makeActiveIfNone: true);

                var killedFlag = 0;
                var unexpectedExitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var proxyRestoredTcs = new TaskCompletionSource<ProxyRegistrySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
                ctrlLive.Core.UnexpectedExit += code => unexpectedExitTcs.TrySetResult(code);
                ctrlLive.StateChanged += () =>
                {
                    if (Volatile.Read(ref killedFlag) != 0 && !ctrlLive.Core.IsRunning)
                    {
                        var snap = liveProxy.ReadSnapshot();
                        if (string.Equals(snap.Server.Value, "10.0.0.5:8080", StringComparison.OrdinalIgnoreCase) &&
                            !ctrlLive.SystemProxy.HasPendingUnrestoredOwnership)
                        {
                            proxyRestoredTcs.TrySetResult(snap);
                        }
                    }
                };

                try
                {
                    await ctrlLive.StartCoreAsync(cts.Token);
                    Assert.True(ctrlLive.Core.IsRunning);
                    var corePid = ctrlLive.Core.ProcessId;
                    Assert.True(corePid.HasValue);
                    Assert.Equal($"127.0.0.1:{mixedPort}", liveProxy.ReadSnapshot().Server.Value);

                    // Kill ONLY this isolated child fletch.exe PID
                    Volatile.Write(ref killedFlag, 1);
                    using (var coreProc = Process.GetProcessById(corePid.Value))
                    {
                        coreProc.Kill();
                    }

                    var coreExitCode = await unexpectedExitTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.NotEqual(0, coreExitCode);

                    var restoredSnap = await proxyRestoredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal("1", restoredSnap.Enable.Value);
                    Assert.Equal("10.0.0.5:8080", restoredSnap.Server.Value);
                    liveCoreNote = $"real-fletch-killed(pid={corePid.Value},code={coreExitCode},proxy-restored)";
                }
                finally
                {
                    await ctrlLive.ShutdownAsync();
                }
            }

            rows.Add(new(
                "04b SwitchTun+Core",
                $"Process.Kill mid SwitchTunMode (exit={exitCode}) + {liveCoreNote}",
                "Tun=true Owned=127.0.0.1:17891",
                $"{jBefore} -> {jR1} -> {jR2}",
                $"{sR1} -> {sR2}",
                "PASS (proxy healed, SwitchTun reconciled)"));
        }

        LogAbruptExitSummary([.. rows]);
    }

    [Fact]
    public async Task AbruptExit_05_KilledMidRollback_RepeatedRestartsStable()
    {
        var dir = Path.Combine(_tempDir, "abrupt-05-mid-rollback");
        var proxyFile = Path.Combine(_tempDir, "abrupt-05-proxy.json");
        var emptyBin = Path.Combine(dir, "no-bin");
        Directory.CreateDirectory(dir);

        var seedStore = new AppStore(dir);
        seedStore.UpdateSettings(s => s.Language = "en");
        var subA = seedStore.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-a",
            Name = "Stable Profile A",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Node-A-01", Type = "socks5", Server = "127.0.0.1", Port = 1095 }]
        }, makeActiveIfNone: true);
        var subB = seedStore.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-b",
            Name = "Candidate Profile B",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Node-B-01", Type = "socks5", Server = "127.0.0.1", Port = 1096 }]
        }, makeActiveIfNone: false);
        var hashA = subA.ConfigHash;
        var hashB = subB.ConfigHash;
        var proxy = new FileBackedSystemProxyBackend(proxyFile);

        // Child 1: switches to sub-b, writes ActivateProfile(RollingBack), kills before rollback finishes
        var exit1 = await RunChildAndWaitForAbruptExitAsync(
            "s5_kill_mid_rollback",
            dir,
            proxyFile,
            new Dictionary<string, string>
            {
                [EnvAbruptPrevHash] = hashA,
                [EnvAbruptTargetHash] = hashB
            });

        var pendingAfterKill1 = new TransactionJournal(dir).ListPending();
        var recKill1 = Assert.Single(pendingAfterKill1);
        Assert.Equal("ActivateProfile", recKill1.OperationType);
        Assert.Equal("RollingBack", recKill1.Phase);
        Assert.Equal(0, recKill1.RetryCount);
        Assert.Equal("sub-b", new AppStore(dir).ActiveSubId);

        // Child 2 (nested kill mid-rollback): runs ReconcileStartupConsistencyAsync which increments RetryCount=1
        // and kills inside BeforePersistIndexHookForTest right before CommitProfileActivation("sub-a") writes config.json!
        var exit2 = await RunChildAndWaitForAbruptExitAsync("s5_kill_during_reconcile_rollback", dir, proxyFile);

        var pendingBefore = new TransactionJournal(dir).ListPending();
        var recKill2 = Assert.Single(pendingBefore);
        Assert.Equal("ActivateProfile", recKill2.OperationType);
        Assert.Equal("RollingBack", recKill2.Phase);
        Assert.Equal(1, recKill2.RetryCount);
        Assert.Equal("sub-b", new AppStore(dir).ActiveSubId);
        var jBefore = FormatJournalState(pendingBefore);

        // Restart #1: continues rollback -> restores sub-a (H_a), verifies rollback, completes journal -> Synced
        string jR1, sR1, configDigestAfterR1;
        long selRevAfterR1;
        using (var ctrl1 = new DartController(dir, emptyBin, proxy))
        {
            await ctrl1.ReconcileStartupConsistencyAsync();
            Assert.Equal("sub-a", ctrl1.Store.ActiveSubId);
            Assert.Equal(hashA, ctrl1.Store.GetSubscriptionMetadata("sub-a")?.ConfigHash);
            Assert.Equal("Node-A-01", Assert.Single(ctrl1.Store.GetSubscription("sub-a")!.Nodes).Name);
            Assert.Empty(ctrl1.Transactions.ListPending());
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl1.ConsistencyState);
            selRevAfterR1 = ctrl1.Store.SelectionRevision;
            configDigestAfterR1 = FileUtils.Sha256File(ctrl1.Store.ConfigPath);
            jR1 = FormatJournalState(ctrl1.Transactions.ListPending());
            sR1 = ctrl1.ConsistencyState.ToString();
        }

        // Restart #2: 100% idempotent — sub-a stays active, SelectionRevision & StoreMutationVersion & config.json unchanged, journal empty, Synced
        string jR2, sR2;
        using (var ctrl2 = new DartController(dir, emptyBin, proxy))
        {
            var mutVerBeforeR2 = ctrl2.Store.StoreMutationVersion;
            var selRevBeforeR2 = ctrl2.Store.SelectionRevision;
            await ctrl2.ReconcileStartupConsistencyAsync();
            Assert.Equal("sub-a", ctrl2.Store.ActiveSubId);
            Assert.Equal(hashA, ctrl2.Store.GetSubscriptionMetadata("sub-a")?.ConfigHash);
            Assert.Equal(selRevAfterR1, ctrl2.Store.SelectionRevision);
            Assert.Equal(selRevBeforeR2, ctrl2.Store.SelectionRevision);
            Assert.Equal(mutVerBeforeR2, ctrl2.Store.StoreMutationVersion);
            Assert.Equal(configDigestAfterR1, FileUtils.Sha256File(ctrl2.Store.ConfigPath));
            Assert.Empty(ctrl2.Transactions.ListPending());
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl2.ConsistencyState);
            jR2 = FormatJournalState(ctrl2.Transactions.ListPending());
            sR2 = ctrl2.ConsistencyState.ToString();
        }

        LogAbruptExitSummary(new AbruptExitSummaryRow(
            "05 KilledMidRollback",
            $"2x Process.Kill mid-rollback (exits={exit1},{exit2})",
            $"Active=sub-b->sub-a ({hashA[..8]})",
            $"{jBefore} -> {jR1} -> {jR2}",
            $"{sR1} -> {sR2}",
            $"PASS (sub-a restored, SelRev={selRevAfterR1} stable)"));
    }

    [Fact]
    public async Task ProfileActivationService_And_BackupRestoreService_DirectExtraction_PreservesRollbackRecoveryAndRestartSafety()
    {
        // Part 1: ProfileActivationService direct extraction, candidate snapshot, rollback without re-entry,
        // and compensation failure leaving RecoveryRequired intact across restart.
        {
            var dir = Path.Combine(_tempDir, "batch5-activation");
            var proxyFile = Path.Combine(_tempDir, "batch5-activation-proxy.json");
            var emptyBin = Path.Combine(dir, "no-bin");
            Directory.CreateDirectory(dir);
            var proxy = new FileBackedSystemProxyBackend(proxyFile);

            string subAId, subBId, subBHash;
            using (var ctrl = new DartController(dir, emptyBin, proxy))
            {
                Assert.NotNull(ctrl.ProfileActivation);
                Assert.NotNull(ctrl.BackupRestore);
                ctrl.Store.UpdateSettings(s =>
                {
                    s.Language = "en";
                    s.EnableTun = false;
                    s.AutoSetSystemProxy = false;
                    s.BlockQuic = false;
                    s.UseBuiltinRules = false;
                });

                var subA = ctrl.Store.SaveSubscription(new HydratedSubscription
                {
                    Id = "b5-sub-a",
                    Name = "Batch5 Profile A",
                    Format = "clash",
                    Nodes = [new ProxyNode { Name = "B5-Node-A", Type = "socks5", Server = "127.0.0.1", Port = 1101 }],
                    Raw = "proxies:\n  - { name: B5-Node-A, type: socks5, server: 127.0.0.1, port: 1101 }\n"
                }, makeActiveIfNone: true);
                var subB = ctrl.Store.SaveSubscription(new HydratedSubscription
                {
                    Id = "b5-sub-b",
                    Name = "Batch5 Profile B",
                    Format = "clash",
                    Nodes = [new ProxyNode { Name = "B5-Node-B", Type = "socks5", Server = "127.0.0.1", Port = 1102 }],
                    Raw = "proxies:\n  - { name: B5-Node-B, type: socks5, server: 127.0.0.1, port: 1102 }\n"
                }, makeActiveIfNone: false);
                subAId = subA.Id;
                subBId = subB.Id;
                subBHash = subB.ConfigHash;

                // Verify extracted effective profile & frozen candidate config building
                Assert.Equal(subAId, ctrl.ProfileActivation.GetEffectiveActiveProfileId());
                Assert.Equal(ctrl.ProfileActivation.GetEffectiveActiveProfileId(), ctrl.GetEffectiveActiveProfileId());
                var eff = ctrl.ProfileActivation.GetEffectiveActiveProfile();
                Assert.NotNull(eff);
                Assert.Equal(subAId, eff!.Id);

                var (prepProf, prepBuilt, prepSnap) = await ctrl.ProfileActivation.BuildPreparedCandidateConfigAsync(
                    subB, isPreCommitCandidate: true);
                Assert.Equal(subBId, prepProf.Id);
                Assert.Contains("B5-Node-B", prepBuilt.Yaml);
                Assert.Equal(subBId, prepSnap.EffectiveProfileId);
                Assert.Equal(subBHash, prepSnap.ProfileConfigHash);

                var (valProf, valBuilt) = await ctrl.ProfileActivation.BuildValidatedCandidateConfigAsync(subB);
                Assert.Equal(subBId, valProf.Id);
                Assert.Contains("B5-Node-B", valBuilt.Yaml);

                // Attach mock running core: candidate reload for subB fails while rollback reload for subA succeeds
                var (_, mockApiPort) = AllocateTwoFreePorts();
                ctrl.AttachMockRunningCoreForTest(mockApiPort, initTopology: true);
                var reloadedIds = new List<string>();
                var failRollback = false;
                ctrl.HotReloadTestHook = (prof, _, _, _) =>
                {
                    lock (reloadedIds) reloadedIds.Add(prof.Id);
                    if (string.Equals(prof.Id, subBId, StringComparison.Ordinal)) return Task.FromResult(false);
                    return Task.FromResult(!failRollback);
                };

                // 1a: Activation failure triggers rollback via CompensateActiveKernelUnlockedAsync without re-entering CoreLifecycleLane
                await Assert.ThrowsAsync<InvalidOperationException>(() => ctrl.ActivateSubscriptionAsync(subBId));
                Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);
                Assert.Equal(subAId, ctrl.Store.ActiveSubId);
                Assert.Equal(subAId, ctrl.AppliedProfileId);
                Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConfigApplyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);
                Assert.Empty(ctrl.Transactions.ListPending());
                Assert.Equal([subBId, subAId], reloadedIds);

                // 1b: Compensation failure throws OperationRecoveryException and preserves ActivateProfile in RecoveryRequired
                reloadedIds.Clear();
                failRollback = true;
                var recEx = await Assert.ThrowsAsync<OperationRecoveryException>(() =>
                    ctrl.ProfileActivation.ActivateSubscriptionAsync(subBId));
                Assert.Equal(OperationResultStatus.FailedWithRecoveryRequired, recEx.Status);
                Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);
                Assert.Equal(CoreRuntimeState.Faulted, ctrl.RuntimeState);
                Assert.Equal(subAId, ctrl.Store.ActiveSubId);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.RecoveryRequired, ctrl.RecoverySummary.State);
                Assert.Equal("recovery-required", ctrl.CaptureRuntimeStatusSnapshotSync().RecoveryState);
                Assert.Equal([subBId, subAId], reloadedIds);

                var pendingAct = Assert.Single(ctrl.Transactions.ListPending());
                Assert.Equal("ActivateProfile", pendingAct.OperationType);
                Assert.Equal("RecoveryRequired", pendingAct.Phase);
                Assert.Equal(subAId, pendingAct.PreviousValue);
                Assert.Equal(subBId, pendingAct.TargetValue);
                Assert.Equal(subBHash, pendingAct.TargetRevision);
                Assert.False(string.IsNullOrWhiteSpace(pendingAct.FailureReason));

                await ctrl.ShutdownAsync();
            }

            // Restart after failed compensation: RecoveryRequired journal MUST survive restart until verified activation succeeds
            using (var ctrlRestart = new DartController(dir, emptyBin, proxy))
            {
                await ctrlRestart.ReconcileStartupConsistencyAsync();
                Assert.Equal(subAId, ctrlRestart.Store.ActiveSubId);
                var recRestart = Assert.Single(ctrlRestart.Transactions.ListPending());
                Assert.Equal("ActivateProfile", recRestart.OperationType);
                Assert.Equal("RecoveryRequired", recRestart.Phase);
                Assert.Equal(0, recRestart.RetryCount);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrlRestart.ConsistencyState);
                Assert.Equal("recovery-required", ctrlRestart.CaptureRuntimeStatusSnapshotSync().RecoveryState);

                // Verified activation clears the superseded RecoveryRequired journal cleanly with zero re-entry violations
                var (_, mockApiPort2) = AllocateTwoFreePorts();
                ctrlRestart.AttachMockRunningCoreForTest(mockApiPort2, initTopology: true);
                ctrlRestart.HotReloadTestHook = (_, _, _, _) => Task.FromResult(true);

                await ctrlRestart.ActivateSubscriptionAsync(subBId);
                Assert.Equal(0, ctrlRestart.Runtime.ReentrancyViolationCount);
                Assert.Equal(subBId, ctrlRestart.Store.ActiveSubId);
                Assert.Equal(subBId, ctrlRestart.AppliedProfileId);
                Assert.Empty(ctrlRestart.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrlRestart.ConfigApplyState);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrlRestart.ConsistencyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrlRestart.RecoverySummary.State);
                Assert.Equal("healthy", ctrlRestart.CaptureRuntimeStatusSnapshotSync().RecoveryState);
                await ctrlRestart.ShutdownAsync();
            }
        }

        // Part 2: BackupRestoreService direct extraction — post-commit core start failure preserves RestoreBackup
        // in RecoveryRequired (ConfigApplyState=SavedNotApplied, RecoveryState="recovery-required") across 2 startups
        // and clears ONLY when verified recovery succeeds.
        {
            var dir = Path.Combine(_tempDir, "batch5-backup");
            var proxyFile = Path.Combine(_tempDir, "batch5-backup-proxy.json");
            var emptyBin = Path.Combine(dir, "no-bin");
            Directory.CreateDirectory(dir);
            var proxy = new FileBackedSystemProxyBackend(proxyFile);
            var backupPath = Path.Combine(_tempDir, "batch5-backup.json");
            string expectedBackupHash;

            using (var ctrl = new DartController(dir, emptyBin, proxy))
            {
                ctrl.Store.UpdateSettings(s =>
                {
                    s.Language = "en";
                    s.EnableTun = false;
                    s.AutoSetSystemProxy = false;
                    s.BlockQuic = false;
                    s.UseBuiltinRules = false;
                });
                var backupSub = ctrl.Store.SaveSubscription(new HydratedSubscription
                {
                    Id = "b5-backup-target",
                    Name = "Batch5 Backup Target",
                    Format = "clash",
                    Nodes = [new ProxyNode { Name = "B5-Backup-Node", Type = "socks5", Server = "127.0.0.1", Port = 1103 }],
                    Raw = "proxies:\n  - { name: B5-Backup-Node, type: socks5, server: 127.0.0.1, port: 1103 }\n"
                }, makeActiveIfNone: true);
                expectedBackupHash = backupSub.ConfigHash;
                ctrl.Backups.ExportBackup(backupPath);

                // Switch live store to a different profile and attach mock running core
                ctrl.Store.SaveSubscription(new HydratedSubscription
                {
                    Id = "b5-live-orig",
                    Name = "Batch5 Live Orig",
                    Format = "clash",
                    Nodes = [new ProxyNode { Name = "B5-Live-Node", Type = "socks5", Server = "127.0.0.1", Port = 1104 }],
                    Raw = "proxies:\n  - { name: B5-Live-Node, type: socks5, server: 127.0.0.1, port: 1104 }\n"
                }, makeActiveIfNone: false);
                ctrl.Store.ActiveSubId = "b5-live-orig";

                var (_, mockApiPort) = AllocateTwoFreePorts();
                ctrl.AttachMockRunningCoreForTest(mockApiPort, initTopology: true);
                ctrl.Runtime.StopCoreTestHook = () =>
                {
                    ctrl.Runtime.ForceCoreRunningForTest = false;
                    return Task.CompletedTask;
                };
                ctrl.Runtime.StartCoreTestHook = (_, _) =>
                    throw new InvalidOperationException("Simulated post-restore core start failure");

                // Preflight invalid token rejects cleanly before stopping core
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ctrl.BackupRestore.RestoreSelectedBackupAsync("bad-token"));
                Assert.True(ctrl.Runtime.IsCoreRunning);
                Assert.Equal("b5-live-orig", ctrl.Store.ActiveSubId);
                Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);

                // Valid backup commits to store, then post-commit core start fails -> RecoveryRequired + SavedNotApplied
                var summary = ctrl.Backups.SelectBackupFile(backupPath);
                var startErr = await ctrl.RestoreSelectedBackupAsync(summary.Token);
                Assert.False(string.IsNullOrWhiteSpace(startErr));
                Assert.Contains("Simulated post-restore core start failure", startErr);
                Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);
                Assert.False(ctrl.Runtime.IsCoreRunning);
                Assert.Equal(CoreRuntimeState.Faulted, ctrl.RuntimeState);
                Assert.Equal("b5-backup-target", ctrl.Store.ActiveSubId);
                Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.RecoveryRequired, ctrl.RecoverySummary.State);

                var statusSnap = ctrl.CaptureRuntimeStatusSnapshotSync();
                Assert.Equal("saved-not-applied", statusSnap.ConfigApplyState);
                Assert.Equal("recovery-required", statusSnap.RecoveryState);
                Assert.Equal("recovery-required", statusSnap.ConsistencyState);

                var rec = Assert.Single(ctrl.Transactions.ListPending());
                Assert.Equal("RestoreBackup", rec.OperationType);
                Assert.Equal("RecoveryRequired", rec.Phase);
                Assert.Equal("b5-backup-target", rec.TargetValue);
                Assert.StartsWith("bm1:", rec.TargetRevision, StringComparison.Ordinal);
                Assert.Equal(BackupManifestVerifier.ComputeFromStore(ctrl.Store).ManifestToken, rec.TargetRevision);
                Assert.True(rec.RequiresActiveProfile);
                Assert.False(string.IsNullOrWhiteSpace(rec.FailureReason));
                Assert.Equal(0, rec.RetryCount);

                await ctrl.ShutdownAsync();
            }

            // Startup #1: RestoreBackup RecoveryRequired MUST survive startup & manual reconcile while core is stopped
            using (var ctrl1 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl1.ReconcileStartupConsistencyAsync();
                Assert.Equal("b5-backup-target", ctrl1.Store.ActiveSubId);
                Assert.Equal(expectedBackupHash, ctrl1.Store.GetSubscriptionMetadata("b5-backup-target")?.ConfigHash);
                var rec1 = Assert.Single(ctrl1.Transactions.ListPending());
                Assert.Equal("RestoreBackup", rec1.OperationType);
                Assert.Equal("RecoveryRequired", rec1.Phase);
                Assert.Equal(0, rec1.RetryCount);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl1.ConsistencyState);
                Assert.Equal("recovery-required", ctrl1.CaptureRuntimeStatusSnapshotSync().RecoveryState);

                var manualSnap = await ctrl1.ReconcilePendingRecoveryAsync();
                Assert.Equal(RecoveryHealthState.RecoveryRequired, manualSnap.State);
                Assert.Single(ctrl1.Transactions.ListPending());
            }

            // Startup #2: RestoreBackup RecoveryRequired STILL preserved -> verified apply clears journal to Synced/healthy
            await using var mockApi = new LoopbackMockClashApiServer();
            using (var ctrl2 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl2.ReconcileStartupConsistencyAsync();
                Assert.Equal("b5-backup-target", ctrl2.Store.ActiveSubId);
                var rec2 = Assert.Single(ctrl2.Transactions.ListPending());
                Assert.Equal("RestoreBackup", rec2.OperationType);
                Assert.Equal("RecoveryRequired", rec2.Phase);
                Assert.Equal(0, rec2.RetryCount);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl2.ConsistencyState);
                Assert.Equal("recovery-required", ctrl2.CaptureRuntimeStatusSnapshotSync().RecoveryState);

                ctrl2.AttachMockRunningCoreForTest(mockApi.Port, initTopology: true, markApplied: false);
                Assert.Single(ctrl2.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl2.ConsistencyState);

                using var retryCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await ctrl2.RetryApplyPendingConfigAsync(retryCts.Token);
                Assert.True(mockApi.ReloadCount >= 1);
                Assert.Equal(0, ctrl2.Runtime.ReentrancyViolationCount);
                Assert.Empty(ctrl2.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl2.ConfigApplyState);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl2.ConsistencyState);
                Assert.Equal(RecoveryHealthState.Healthy, ctrl2.RecoverySummary.State);
                Assert.Equal("healthy", ctrl2.CaptureRuntimeStatusSnapshotSync().RecoveryState);
                Assert.Equal(ctrl2.DesiredConfigVersion, ctrl2.AppliedConfigVersion);
                Assert.False(ctrl2.HasUnappliedChanges);
                await ctrl2.ShutdownAsync();
            }

            // Startup #3: Verified recovery remains cleanly cleared
            using (var ctrl3 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl3.ReconcileStartupConsistencyAsync();
                Assert.Equal("b5-backup-target", ctrl3.Store.ActiveSubId);
                Assert.Empty(ctrl3.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl3.ConsistencyState);
                Assert.Equal("healthy", ctrl3.CaptureRuntimeStatusSnapshotSync().RecoveryState);
            }
        }
    }

    [Fact]
    public async Task RestoreBackup_Issue21_ConsecutiveStartups_PreserveJournalAndProtectedFiles_UntilLegitimateRecovery()
    {
        // A. "wrong-revision" and empty TargetRevision in RecoveryRequired / CommittedIndex with no active sub
        // MUST preserve BOTH journal record AND ProtectedFiles across 2 consecutive startups + PruneOrphanPayloads.
        foreach (var (caseName, targetRev, initialPhase) in new[]
        {
            ("wrong-rev-recreq", "wrong-revision", "RecoveryRequired"),
            ("wrong-rev-committed", "wrong-revision", "CommittedIndex"),
            ("empty-rev-committed", "", "CommittedIndex"),
            ("empty-rev-recreq", "", "RecoveryRequired")
        })
        {
            var dir = Path.Combine(_tempDir, $"i21-{caseName}");
            var emptyBin = Path.Combine(dir, "no-bin");
            var proxy = new FileBackedSystemProxyBackend(Path.Combine(_tempDir, $"i21-{caseName}-proxy.json"));
            Directory.CreateDirectory(dir);
            var protectedName = $"keep-{caseName}.json";
            string protectedPath;
            string txId;

            using (var seed = new DartController(dir, emptyBin, proxy))
            {
                seed.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
                protectedPath = Path.Combine(seed.Store.ProfilesDirectory, protectedName);
                File.WriteAllText(protectedPath, """{"protected":true}""");
                txId = seed.Transactions.Begin(
                    operationType: "RestoreBackup",
                    resourceId: null,
                    previousValue: null,
                    targetValue: null,
                    phase: initialPhase,
                    protectedFiles: [protectedName],
                    targetRevision: targetRev,
                    requiresActiveProfile: false).TransactionId;
            }

            // 2 consecutive startups + PruneOrphanPayloads + manual reconcile + manual retry must keep journal & protected file
            for (var boot = 1; boot <= 2; boot++)
            {
                using var ctrl = new DartController(dir, emptyBin, proxy);
                await ctrl.ReconcileStartupConsistencyAsync();
                ctrl.Store.PruneOrphanPayloads();
                var kept = Assert.Single(ctrl.Transactions.ListPending());
                Assert.Equal(txId, kept.TransactionId);
                Assert.Equal("RecoveryRequired", kept.Phase);
                Assert.Equal(0, kept.RetryCount);
                Assert.True(File.Exists(protectedPath), $"Boot {boot}: Protected file must survive for {caseName}.");
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
                Assert.Equal(RecoveryHealthState.RecoveryRequired, ctrl.RecoverySummary.State);

                var manual = await ctrl.ReconcilePendingRecoveryAsync();
                Assert.Equal(RecoveryHealthState.RecoveryRequired, manual.State);
                Assert.Single(ctrl.Transactions.ListPending());

                var retry = await ctrl.RetryPendingRecoveryTransactionAsync(txId);
                Assert.Equal(RecoveryHealthState.RecoveryRequired, retry.State);
                Assert.Single(ctrl.Transactions.ListPending());
                Assert.True(File.Exists(protectedPath));
            }
        }

        // B. "empty-store" MUST be rejected when custom nodes / local rules / custom rule-sets exist (no active sub),
        // and complete cleanly only once the store is genuinely empty.
        {
            var dir = Path.Combine(_tempDir, "i21-empty-store-nonempty-data");
            var emptyBin = Path.Combine(dir, "no-bin");
            var proxy = new FileBackedSystemProxyBackend(Path.Combine(_tempDir, "i21-empty-store-proxy.json"));
            Directory.CreateDirectory(dir);
            string txRecReq, txCommitted;
            using (var ctrl = new DartController(dir, emptyBin, proxy))
            {
                ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
                ctrl.Store.SaveLocalRule(new LocalRuleRecord
                {
                    Id = "lr-only", Name = "Only Local Rule", Mode = "structured",
                    MatchType = "domain_suffix", Target = "direct", Values = ["only.example"], Enabled = true
                });
                txRecReq = ctrl.Transactions.Begin("RestoreBackup", null, null, null, "RecoveryRequired",
                    targetRevision: "empty-store", requiresActiveProfile: false).TransactionId;
                txCommitted = ctrl.Transactions.Begin("RestoreBackup", null, null, null, "CommittedIndex",
                    targetRevision: "empty-store", requiresActiveProfile: false).TransactionId;

                await ctrl.ReconcileStartupConsistencyAsync();
                Assert.Equal(2, ctrl.Transactions.ListPending().Count);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);

                // Remove local rule -> now truly empty -> reconcile completes both cleanly & stays healthy on repeat
                Assert.True(ctrl.Store.RemoveLocalRule("lr-only"));
                var healthy = await ctrl.ReconcilePendingRecoveryAsync();
                Assert.Equal(RecoveryHealthState.Healthy, healthy.State);
                Assert.Empty(ctrl.Transactions.ListPending());
                var repeat = await ctrl.ReconcilePendingRecoveryAsync();
                Assert.Equal(RecoveryHealthState.Healthy, repeat.State);
            }
        }

        // C. Mismatched bm1 section preserves journal + ProtectedFiles across 2 consecutive startups,
        // then legitimate backup restore + verified apply completes recovery cleanly and is idempotent.
        {
            var dir = Path.Combine(_tempDir, "i21-bm1-mismatch-then-recover");
            var emptyBin = Path.Combine(dir, "no-bin");
            var proxy = new FileBackedSystemProxyBackend(Path.Combine(_tempDir, "i21-bm1-recover-proxy.json"));
            Directory.CreateDirectory(dir);
            var backupAPath = Path.Combine(_tempDir, "i21-backup-a.json");
            var backupBPath = Path.Combine(_tempDir, "i21-backup-b.json");
            string protectedPath;
            string expectedManifestB;

            using (var prep = new DartController(dir, emptyBin, proxy))
            {
                prep.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; s.BlockQuic = false; });
                prep.Store.SaveSubscription(new HydratedSubscription
                {
                    Id = "sub-shared", Name = "Shared Sub", Format = "clash",
                    Nodes = [new ProxyNode { Name = "Shared-Node", Type = "socks5", Server = "127.0.0.1", Port = 1120 }],
                    Raw = "proxies:\n  - { name: Shared-Node, type: socks5, server: 127.0.0.1, port: 1120 }\n"
                }, makeActiveIfNone: true);
                prep.Store.SaveLocalRule(new LocalRuleRecord
                {
                    Id = "lr-1", Name = "Rule A", Mode = "structured", MatchType = "domain_suffix",
                    Target = "direct", Values = ["alpha.example"], Enabled = true
                });
                prep.Backups.ExportBackup(backupAPath);

                prep.Store.SaveLocalRule(new LocalRuleRecord
                {
                    Id = "lr-1", Name = "Rule B", Mode = "structured", MatchType = "domain_suffix",
                    Target = "reject", Values = ["beta.example"], Enabled = true
                });
                expectedManifestB = BackupManifestVerifier.ComputeFromStore(prep.Store).ManifestToken!;
                prep.Backups.ExportBackup(backupBPath);

                // Put Backup A on disk while journal expects Backup B's bm1 manifest
                var selA = prep.Backups.SelectBackupFile(backupAPath);
                prep.Backups.CommitPreparedRestore(prep.Backups.PrepareRestore(selA.Token));
                var protectedName = "keep-bm1-mismatch.json";
                protectedPath = Path.Combine(prep.Store.ProfilesDirectory, protectedName);
                File.WriteAllText(protectedPath, """{"keep":true}""");
                prep.Transactions.Begin("RestoreBackup", "sub-shared", "sub-shared", "sub-shared", "RecoveryRequired",
                    protectedFiles: [protectedName], targetRevision: expectedManifestB, requiresActiveProfile: true);
            }

            // 2 consecutive startups preserve journal + protected file and explicitly name "localRules"
            for (var boot = 1; boot <= 2; boot++)
            {
                using var ctrl = new DartController(dir, emptyBin, proxy);
                await ctrl.ReconcileStartupConsistencyAsync();
                ctrl.Store.PruneOrphanPayloads();
                var kept = Assert.Single(ctrl.Transactions.ListPending());
                Assert.Equal("RecoveryRequired", kept.Phase);
                Assert.Equal(0, kept.RetryCount);
                Assert.True(File.Exists(protectedPath));
                Assert.Contains("localRules", ctrl.RecoverySummary.MessageEn ?? "", StringComparison.Ordinal);
                Assert.Contains("localRules", ctrl.RecoverySummary.MessageZh ?? "", StringComparison.Ordinal);
            }

            // Now legitimately restore Backup B (with stopped core -> supersedes cleanly) and verify idempotence
            await using var mockApi = new LoopbackMockClashApiServer();
            using (var ctrl = new DartController(dir, emptyBin, proxy))
            {
                var selB = ctrl.Backups.SelectBackupFile(backupBPath);
                ctrl.Backups.CommitPreparedRestore(ctrl.Backups.PrepareRestore(selB.Token));
                ctrl.AttachMockRunningCoreForTest(mockApi.Port, initTopology: true, markApplied: false);

                using var retryCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var afterRetry = await ctrl.RetryPendingRecoveryTransactionAsync(ct: retryCts.Token);
                Assert.Equal(RecoveryHealthState.Healthy, afterRetry.State);
                Assert.Empty(ctrl.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);

                // Repeat reconcile is idempotent
                var afterRepeat = await ctrl.ReconcilePendingRecoveryAsync(retryCts.Token);
                Assert.Equal(RecoveryHealthState.Healthy, afterRepeat.State);
                Assert.Empty(ctrl.Transactions.ListPending());
                await ctrl.ShutdownAsync();
            }
        }
    }

    [Fact]
    public async Task RestoreBackup_Issue22_IdenticalActiveSub_SectionMismatches_FileCorruption_AndEdgeStoreTypes()
    {
        var baseDir = Path.Combine(_tempDir, "i22-sections");
        Directory.CreateDirectory(baseDir);

        static BackupData CreateBaseBackup() => new()
        {
            ActiveSub = "sub-active",
            Selected = "Active-01",
            Settings = new AppSettings
            {
                Language = "en", MixedPort = 17890, ClashApiPort = 19090, EnableTun = false,
                AutoSetSystemProxy = false, BlockQuic = false, UseBuiltinRules = false,
                EnableDnsOverride = true, DnsRemote = "https://1.1.1.1/dns-query", DnsLocal = "https://223.5.5.5/dns-query",
                TunBypassDomains = ["corp.internal"]
            },
            Subscriptions =
            [
                new HydratedSubscription
                {
                    Id = "sub-active", Name = "Active Profile", Format = "clash",
                    Nodes = [new ProxyNode { Name = "Active-01", Type = "socks5", Server = "127.0.0.1", Port = 1130 }],
                    Raw = "proxies:\n  - { name: Active-01, type: socks5, server: 127.0.0.1, port: 1130 }\n"
                },
                new HydratedSubscription
                {
                    Id = "sub-secondary", Name = "Secondary A", Url = "https://example.test/sec-a", Format = "clash",
                    AutoUpdateMinutes = 60,
                    Nodes = [new ProxyNode { Name = "Sec-01", Type = "socks5", Server = "127.0.0.1", Port = 1131 }],
                    Raw = "proxies:\n  - { name: Sec-01, type: socks5, server: 127.0.0.1, port: 1131 }\n"
                }
            ],
            CustomNodes =
            [
                new CustomNodeRecord
                {
                    Id = "cn-1", Enabled = true,
                    Node = new ProxyNode { Name = "Custom-A", Type = "socks5", Server = "127.0.0.1", Port = 1132 }
                }
            ],
            LocalRules =
            [
                new LocalRuleRecord
                {
                    Id = "lr-1", Name = "Rule One", Mode = "structured", MatchType = "domain_suffix",
                    Target = "direct", Values = ["first.example"], Enabled = true
                },
                new LocalRuleRecord
                {
                    Id = "lr-2", Name = "Rule Two", Mode = "structured", MatchType = "domain_suffix",
                    Target = "reject", Values = ["second.example"], Enabled = true
                }
            ],
            CustomRuleSets =
            [
                new HydratedCustomRuleSet
                {
                    Id = "crs-1", Name = "Remote Rules", Url = "https://example.test/crs.txt", Target = "proxy",
                    Enabled = true, Rules = ["DOMAIN-SUFFIX,one.example,PROXY", "DOMAIN-SUFFIX,two.example,PROXY"]
                }
            ]
        };

        var backupA = CreateBaseBackup();
        var activeHashA = ModelFingerprints.ConfigFingerprint(backupA.Subscriptions[0]);

        // Helper: verify hybrid/partial state (disk has Backup A, journal expects Backup B with IDENTICAL active sub hash)
        async Task AssertSectionMismatchAsync(string caseId, BackupData backupB, string expectedSection, Action<DartController>? corruptDisk = null)
        {
            Assert.Equal(activeHashA, ModelFingerprints.ConfigFingerprint(backupB.Subscriptions[0]));
            var dir = Path.Combine(baseDir, caseId);
            var emptyBin = Path.Combine(dir, "no-bin");
            var proxy = new FileBackedSystemProxyBackend(Path.Combine(baseDir, $"{caseId}-proxy.json"));
            using var ctrl = new DartController(dir, emptyBin, proxy);
            ctrl.Store.ReplaceSnapshot(backupA);
            var targetManifest = BackupManifestVerifier.ComputeExpectedForSnapshot(backupB).ToToken();
            corruptDisk?.Invoke(ctrl);

            var rec = ctrl.Transactions.Begin(
                "RestoreBackup", "sub-active", "sub-active", "sub-active", "CommittedIndex",
                targetRevision: targetManifest, requiresActiveProfile: true);
            await ctrl.ReconcileStartupConsistencyAsync();

            var kept = Assert.Single(ctrl.Transactions.ListPending());
            Assert.Equal(rec.TransactionId, kept.TransactionId);
            Assert.Equal("RecoveryRequired", kept.Phase);
            Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
            Assert.Contains(expectedSection, ctrl.RecoverySummary.MessageEn ?? "", StringComparison.Ordinal);
            Assert.Contains(expectedSection, ctrl.RecoverySummary.MessageZh ?? "", StringComparison.Ordinal);
        }

        // (a) Non-active subscription metadata & content difference -> reports "subscriptions"
        var bSubMeta = CreateBaseBackup();
        bSubMeta.Subscriptions[1].Name = "Secondary B";
        bSubMeta.Subscriptions[1].AutoUpdateMinutes = 180;
        await AssertSectionMismatchAsync("a-sub-meta", bSubMeta, "subscriptions");

        var bSubNodes = CreateBaseBackup();
        bSubNodes.Subscriptions[1].Nodes[0].Port = 1999;
        await AssertSectionMismatchAsync("a-sub-nodes", bSubNodes, "subscriptions");

        // (b) Custom nodes difference -> reports "customNodes"
        var bCustom = CreateBaseBackup();
        bCustom.CustomNodes[0].Enabled = false;
        await AssertSectionMismatchAsync("b-custom-nodes", bCustom, "customNodes");

        // (c) Local rules difference including exact rule order swap -> reports "localRules"
        var bRulesSwap = CreateBaseBackup();
        (bRulesSwap.LocalRules[0], bRulesSwap.LocalRules[1]) = (bRulesSwap.LocalRules[1], bRulesSwap.LocalRules[0]);
        await AssertSectionMismatchAsync("c-local-rules-swap", bRulesSwap, "localRules");

        // (d) Custom rule-set target and rules difference -> reports "customRuleSets"
        var bCrsTarget = CreateBaseBackup();
        bCrsTarget.CustomRuleSets[0].Target = "direct";
        await AssertSectionMismatchAsync("d-crs-target", bCrsTarget, "customRuleSets");

        var bCrsRules = CreateBaseBackup();
        bCrsRules.CustomRuleSets[0].Rules = ["DOMAIN-SUFFIX,changed.example,PROXY"];
        await AssertSectionMismatchAsync("d-crs-rules", bCrsRules, "customRuleSets");

        // (e) DNS / port settings difference -> reports "settings"
        var bSettings = CreateBaseBackup();
        bSettings.Settings.MixedPort = 17899;
        bSettings.Settings.DnsRemote = "https://8.8.8.8/dns-query";
        await AssertSectionMismatchAsync("e-settings", bSettings, "settings");

        // (f) Missing / corrupted payload files (DataFile, RawFile, CRS PayloadFile) -> reports "files"
        await AssertSectionMismatchAsync("f-missing-datafile", CreateBaseBackup(), "files", ctrl =>
        {
            foreach (var f in Directory.GetFiles(ctrl.Store.ProfilesDirectory, "*.json")) File.Delete(f);
        });
        await AssertSectionMismatchAsync("f-corrupt-datafile", CreateBaseBackup(), "files", ctrl =>
        {
            var first = Directory.GetFiles(ctrl.Store.ProfilesDirectory, "*.json").First();
            File.WriteAllText(first, "{corrupt-json");
        });
        await AssertSectionMismatchAsync("f-missing-rawfile", CreateBaseBackup(), "files", ctrl =>
        {
            foreach (var f in Directory.GetFiles(ctrl.Store.ProfilesDirectory, "*.raw")) File.Delete(f);
        });
        await AssertSectionMismatchAsync("f-missing-crsfile", CreateBaseBackup(), "files", ctrl =>
        {
            foreach (var f in Directory.GetFiles(ctrl.Store.RemoteRulesDirectory, "*.json")) File.Delete(f);
        });

        // Edge store types end-to-end via BackupRestoreService:
        // 1. Truly empty store -> bm1:... emitted and verified cleanly
        {
            var dir = Path.Combine(baseDir, "edge-truly-empty");
            var proxy = new FileBackedSystemProxyBackend(Path.Combine(baseDir, "edge-empty-proxy.json"));
            var emptyBakPath = Path.Combine(baseDir, "edge-empty.json");
            using var ctrl = new DartController(dir, Path.Combine(dir, "no-bin"), proxy);
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
            ctrl.Backups.ExportBackup(emptyBakPath);
            var expectedTok = BackupManifestVerifier.ComputeFromStore(ctrl.Store).ManifestToken!;
            Assert.StartsWith("bm1:", expectedTok, StringComparison.Ordinal);

            ctrl.Transactions.Begin("RestoreBackup", null, null, null, "RecoveryRequired",
                targetRevision: expectedTok, requiresActiveProfile: false);
            await ctrl.ReconcileStartupConsistencyAsync();
            Assert.Empty(ctrl.Transactions.ListPending());
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
        }

        // 2. Custom-nodes-only backup (no active sub, HasEffectiveProfile=true) -> post-commit start failure preserves bm1:
        //    then RetryPendingRecoveryTransactionAsync on running mock core completes cleanly & is idempotent
        {
            var dir = Path.Combine(baseDir, "edge-custom-only");
            var emptyBin = Path.Combine(dir, "no-bin");
            var proxy = new FileBackedSystemProxyBackend(Path.Combine(baseDir, "edge-custom-only-proxy.json"));
            var customBakPath = Path.Combine(baseDir, "edge-custom-only.json");
            string expectedTok;

            using (var ctrl = new DartController(dir, emptyBin, proxy))
            {
                ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; s.BlockQuic = false; });
                ctrl.Store.SaveCustomNode(new CustomNodeRecord
                {
                    Id = "cn-only-1", Enabled = true,
                    Node = new ProxyNode { Name = "CustomOnly-Node", Type = "socks5", Server = "127.0.0.1", Port = 1140 }
                });
                expectedTok = BackupManifestVerifier.ComputeFromStore(ctrl.Store).ManifestToken!;
                ctrl.Backups.ExportBackup(customBakPath);

                // Seed a subscription so live core is running on a subscription before restore
                ctrl.Store.SaveSubscription(new HydratedSubscription
                {
                    Id = "sub-before", Name = "Before", Format = "clash",
                    Nodes = [new ProxyNode { Name = "Before-Node", Type = "socks5", Server = "127.0.0.1", Port = 1141 }]
                }, makeActiveIfNone: true);
                var (_, mockPort) = AllocateTwoFreePorts();
                ctrl.AttachMockRunningCoreForTest(mockPort, initTopology: true);
                ctrl.Runtime.StopCoreTestHook = () => { ctrl.Runtime.ForceCoreRunningForTest = false; return Task.CompletedTask; };
                ctrl.Runtime.StartCoreTestHook = (_, _) => throw new InvalidOperationException("Simulated custom-only start fail");

                var sel = ctrl.Backups.SelectBackupFile(customBakPath);
                var err = await ctrl.RestoreSelectedBackupAsync(sel.Token);
                Assert.Contains("Simulated custom-only start fail", err ?? "", StringComparison.Ordinal);

                var pending = Assert.Single(ctrl.Transactions.ListPending());
                Assert.Null(pending.TargetValue);
                Assert.False(pending.RequiresActiveProfile);
                Assert.Equal(expectedTok, pending.TargetRevision);
                Assert.Equal("RecoveryRequired", pending.Phase);
                await ctrl.ShutdownAsync();
            }

            // Survives startup while core is stopped, then RetryPendingRecoveryTransactionAsync completes once mock core reloads
            await using var mockApi = new LoopbackMockClashApiServer();
            using (var ctrl2 = new DartController(dir, emptyBin, proxy))
            {
                await ctrl2.ReconcileStartupConsistencyAsync();
                Assert.Single(ctrl2.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl2.ConsistencyState);

                ctrl2.AttachMockRunningCoreForTest(mockApi.Port, initTopology: true, markApplied: false);
                using var retryCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var res = await ctrl2.RetryPendingRecoveryTransactionAsync(ct: retryCts.Token);
                Assert.Equal(RecoveryHealthState.Healthy, res.State);
                Assert.Empty(ctrl2.Transactions.ListPending());
                Assert.Equal(RuntimeConsistencyState.Synced, ctrl2.ConsistencyState);
                await ctrl2.ShutdownAsync();
            }
        }

        // 3. Local-rules-only backup (no active sub, no custom nodes) -> bm1: verifies while stopped, detects tampering
        {
            var dir = Path.Combine(baseDir, "edge-local-rules-only");
            var emptyBin = Path.Combine(dir, "no-bin");
            var proxy = new FileBackedSystemProxyBackend(Path.Combine(baseDir, "edge-lr-only-proxy.json"));
            using var ctrl = new DartController(dir, emptyBin, proxy);
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
            ctrl.Store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "lr-only-a", Name = "Only Rule", Mode = "structured", MatchType = "domain_suffix",
                Target = "direct", Values = ["rules-only.example"], Enabled = true
            });
            var tok = BackupManifestVerifier.ComputeFromStore(ctrl.Store).ManifestToken!;
            ctrl.Transactions.Begin("RestoreBackup", null, null, null, "RecoveryRequired",
                targetRevision: tok, requiresActiveProfile: false);
            await ctrl.ReconcileStartupConsistencyAsync();
            Assert.Empty(ctrl.Transactions.ListPending());
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);

            // Tamper local rule while expecting original bm1 token -> keeps RecoveryRequired naming localRules
            ctrl.Store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "lr-only-a", Name = "Only Rule", Mode = "structured", MatchType = "domain_suffix",
                Target = "reject", Values = ["rules-only.example"], Enabled = true
            });
            ctrl.Transactions.Begin("RestoreBackup", null, null, null, "RecoveryRequired",
                targetRevision: tok, requiresActiveProfile: false);
            await ctrl.ReconcileStartupConsistencyAsync();
            Assert.Single(ctrl.Transactions.ListPending());
            Assert.Contains("localRules", ctrl.RecoverySummary.MessageEn ?? "", StringComparison.Ordinal);
        }

        // 4. Legacy 64-hex active-sub record completes cleanly with partial-scope semantics; empty-revision stays RecoveryRequired
        {
            var dir = Path.Combine(baseDir, "edge-legacy-and-empty-rev");
            var emptyBin = Path.Combine(dir, "no-bin");
            var proxy = new FileBackedSystemProxyBackend(Path.Combine(baseDir, "edge-legacy-proxy.json"));
            using var ctrl = new DartController(dir, emptyBin, proxy);
            ctrl.Store.UpdateSettings(s => { s.Language = "en"; s.EnableTun = false; s.AutoSetSystemProxy = false; });
            var sub = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-leg", Name = "Legacy", Format = "clash",
                Nodes = [new ProxyNode { Name = "Leg-1", Type = "socks5", Server = "127.0.0.1", Port = 1142 }]
            }, makeActiveIfNone: true);

            ctrl.Transactions.Begin("RestoreBackup", "sub-leg", null, "sub-leg", "CommittedIndex",
                targetRevision: sub.ConfigHash, requiresActiveProfile: true);
            await ctrl.ReconcileStartupConsistencyAsync();
            Assert.Empty(ctrl.Transactions.ListPending());

            ctrl.Transactions.Begin("RestoreBackup", "sub-leg", null, "sub-leg", "CommittedIndex",
                targetRevision: "", requiresActiveProfile: true);
            await ctrl.ReconcileStartupConsistencyAsync();
            Assert.Single(ctrl.Transactions.ListPending());
            Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
        }
    }

    [Fact]
    public async Task StartCore_WithSystemProxyEnabled_DoesNotShowFalseStaleProxyRecoveryBanner_AndRecheckPreservesLiveProxy()
    {
        var dir = Path.Combine(_tempDir, "live-sysproxy-no-false-banner");
        var proxyFile = Path.Combine(_tempDir, "live-sysproxy-state.json");
        var emptyBin = Path.Combine(dir, "no-bin");
        var proxy = new FileBackedSystemProxyBackend(proxyFile);
        proxy.RestoreSnapshot(new ProxyRegistrySnapshot
        {
            Enable = new() { Exists = true, Value = "0" },
            Server = new() { Exists = true, Value = "corp.orig:8080" },
            Override = new() { Exists = true, Value = "*.corp" }
        });

        await using var apiServer = new LoopbackMockClashApiServer();
        using var ctrl = new DartController(dir, emptyBin, proxy);
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "zh";
            s.EnableTun = false;
            s.AutoSetSystemProxy = true;
            s.MixedPort = 17895;
            s.ClashApiPort = apiServer.Port;
        });
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-sysproxy",
            Name = "SysProxy Sub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK-01", Type = "socks5", Server = "127.0.0.1", Port = 1080 }]
        }, makeActiveIfNone: true);

        ctrl.Runtime.StartCoreTestHook = (_, _) =>
        {
            ctrl.Runtime.ForceCoreRunningForTest = true;
            return Task.CompletedTask;
        };
        ctrl.Runtime.StopCoreTestHook = () =>
        {
            ctrl.Runtime.ForceCoreRunningForTest = false;
            return Task.CompletedTask;
        };
        ctrl.HotReloadTestHook = (_, _, _, _) => Task.FromResult(true);

        // 1. Starting core with AutoSetSystemProxy enabled must NOT flag active proxy ownership as stale crash state
        await ctrl.ReconcileStartupConsistencyAsync();
        await ctrl.StartCoreAsync();

        Assert.True(ctrl.Runtime.SystemProxyOn);
        Assert.True(ctrl.SystemProxy.HasPendingUnrestoredOwnership);
        Assert.True(ctrl.SystemProxy.HasActiveLiveOwnership);
        Assert.Equal("1", proxy.ReadSnapshot().Enable.Value);
        Assert.Equal("127.0.0.1:17895", proxy.ReadSnapshot().Server.Value);
        Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);

        var st = await ctrl.GetRuntimeStatusAsync();
        Assert.Equal("healthy", st.RecoveryState);
        Assert.Equal("synced", st.ConsistencyState);
        Assert.Null(st.RecoveryMessage);

        // 2. Saving a rule while running with System Proxy ON must stay Healthy (no false banner from RefreshRecoverySummary)
        await ctrl.SaveLocalRuleAsync(new LocalRuleRecord
        {
            Id = "lr-live-proxy",
            Name = "Live Rule",
            Mode = "structured",
            MatchType = "domain_suffix",
            Target = "direct",
            Values = ["example.org"],
            Enabled = true
        });
        Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);
        Assert.Equal("127.0.0.1:17895", proxy.ReadSnapshot().Server.Value);

        // 3. Clicking Recheck (ReconcilePendingRecoveryAsync) while System Proxy is ON must keep live proxy enabled
        var rechecked = await ctrl.ReconcilePendingRecoveryAsync();
        Assert.Equal(RecoveryHealthState.Healthy, rechecked.State);
        Assert.True(ctrl.Runtime.SystemProxyOn);
        Assert.True(ctrl.SystemProxy.HasActiveLiveOwnership);
        Assert.Equal("1", proxy.ReadSnapshot().Enable.Value);
        Assert.Equal("127.0.0.1:17895", proxy.ReadSnapshot().Server.Value);

        // 4. Stopping core restores original proxy snapshot and clears store ownership
        await ctrl.StopCoreAsync();
        Assert.False(ctrl.Runtime.SystemProxyOn);
        Assert.False(ctrl.SystemProxy.HasPendingUnrestoredOwnership);
        Assert.False(ctrl.SystemProxy.HasActiveLiveOwnership);
        Assert.Equal("0", proxy.ReadSnapshot().Enable.Value);
        Assert.Equal("corp.orig:8080", proxy.ReadSnapshot().Server.Value);
        Assert.Equal(RecoveryHealthState.Healthy, ctrl.RecoverySummary.State);
    }

    [Fact]
    public void AirportProfile_BrandNamedHubAndLocalNodeTakeover_RoutesAllProxyTrafficToSelectedLocalNode()
    {
        const string airportYaml = """
            proxies:
              - { name: "🇭🇰 HK-01", type: ss, server: hk.airport.test, port: 443, cipher: aes-128-gcm, password: p1 }
              - { name: "🇺🇸 US-01", type: ss, server: us.airport.test, port: 443, cipher: aes-128-gcm, password: p2 }
            proxy-groups:
              - { name: "🌺 FlowerCloud", type: select, proxies: ["♻️ 自动选择", "🇭🇰 HK-01", "🇺🇸 US-01"] }
              - { name: "♻️ 自动选择", type: url-test, proxies: ["🇭🇰 HK-01", "🇺🇸 US-01"] }
              - { name: "🇺🇸 美国自动", type: url-test, proxies: ["🇺🇸 US-01"] }
              - { name: "📹 YouTube", type: select, proxies: ["🌺 FlowerCloud", "🇭🇰 HK-01"] }
              - { name: "🤖 OpenAI", type: select, proxies: ["🇺🇸 美国自动", "🇺🇸 US-01"] }
              - { name: "🎯 全球直连", type: select, proxies: ["DIRECT", "🌺 FlowerCloud"] }
              - { name: "🛑 广告拦截", type: select, proxies: ["REJECT", "DIRECT"] }
              - { name: "🐟 漏网之鱼", type: select, proxies: ["🌺 FlowerCloud", "DIRECT"] }
            rule-providers:
              custom_gfw:
                type: http
                behavior: domain
                url: https://rules.example.com/gfw.yaml
                format: yaml
                proxy: "🌺 FlowerCloud"
            rules:
              - DOMAIN-SUFFIX,youtube.com,📹 YouTube
              - DOMAIN-SUFFIX,openai.com,🤖 OpenAI
              - DOMAIN,direct-exit.test,🇭🇰 HK-01
              - DOMAIN-SUFFIX,cn-site.test,🎯 全球直连
              - DOMAIN-SUFFIX,ad-site.test,🛑 广告拦截
              - RULE-SET,custom_gfw,🌺 FlowerCloud
              - MATCH,🐟 漏网之鱼
            """;

        var parsed = SubscriptionService.ParseContent(airportYaml);
        var localNode = new ProxyNode
        {
            Name = "GCP-Tokyo HYBRID",
            CustomNodeId = "local-halo-1",
            Type = "halo",
            Server = "35.213.25.240",
            Port = 443,
            Password = "local-secret-password",
            Network = "auto",
            UdpRelayMode = "stream"
        };
        var profile = new HydratedSubscription
        {
            Id = "sub-airport",
            Name = "MySub",
            Format = "clash",
            Nodes = [localNode, .. parsed.Nodes],
            PolicyGroups = parsed.PolicyGroups,
            ClashRules = parsed.ClashRules,
            ClashRuleProviders = parsed.ClashRuleProviders
        };

        // 1. Under Smart routing (non-local): brand hub 🌺 FlowerCloud, transitive 📹 YouTube & 🐟 漏网之鱼 map to 🚀 Proxy;
        //    service group 🤖 OpenAI keeps its airport region group; Direct/Reject stay DIRECT/REJECT.
        var builtSmart = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { UseBuiltinRules = false, BlockQuic = false },
            Selected = AppConstants.SmartGroup,
            HasGeoData = true
        });
        Assert.False(builtSmart.LocalNodeTakeover);
        Assert.Equal("proxy", builtSmart.EffectiveOverrides["🌺 FlowerCloud"]);
        Assert.Equal("proxy", builtSmart.EffectiveOverrides["📹 YouTube"]);
        Assert.Equal("proxy", builtSmart.EffectiveOverrides["🐟 漏网之鱼"]);
        Assert.Equal("direct", builtSmart.EffectiveOverrides["🎯 全球直连"]);
        Assert.Equal("reject", builtSmart.EffectiveOverrides["🛑 广告拦截"]);
        Assert.Contains($"DOMAIN-SUFFIX,youtube.com,{AppConstants.ProxyGroup}", builtSmart.Rules);
        Assert.Contains($"RULE-SET,custom_gfw,{AppConstants.ProxyGroup}", builtSmart.Rules);
        Assert.Contains($"MATCH,{AppConstants.ProxyGroup}", builtSmart.Rules);
        Assert.Contains("DOMAIN-SUFFIX,openai.com,🤖 OpenAI", builtSmart.Rules);
        Assert.Contains("DOMAIN-SUFFIX,cn-site.test,DIRECT", builtSmart.Rules);
        Assert.Contains("DOMAIN-SUFFIX,ad-site.test,REJECT", builtSmart.Rules);

        // 2. Under Local Node selection: LocalNodeTakeover routes EVERY non-DIRECT/REJECT rule & provider proxy via 🚀 Proxy
        var builtLocal = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { UseBuiltinRules = false, BlockQuic = false },
            Selected = "GCP-Tokyo HYBRID",
            HasGeoData = true
        });
        Assert.True(builtLocal.LocalNodeTakeover);
        Assert.Contains($"DOMAIN-SUFFIX,youtube.com,{AppConstants.ProxyGroup}", builtLocal.Rules);
        Assert.Contains($"DOMAIN-SUFFIX,openai.com,{AppConstants.ProxyGroup}", builtLocal.Rules);
        Assert.Contains($"DOMAIN,direct-exit.test,{AppConstants.ProxyGroup}", builtLocal.Rules);
        Assert.Contains($"RULE-SET,custom_gfw,{AppConstants.ProxyGroup}", builtLocal.Rules);
        Assert.Contains($"MATCH,{AppConstants.ProxyGroup}", builtLocal.Rules);
        Assert.Contains("DOMAIN-SUFFIX,cn-site.test,DIRECT", builtLocal.Rules);
        Assert.Contains("DOMAIN-SUFFIX,ad-site.test,REJECT", builtLocal.Rules);
        Assert.Contains($"proxy: {AppConstants.ProxyGroup}", builtLocal.Yaml);

        // 3. Minimalist airport config whose MATCH directly targets a url-test group (no select hub) also maps MATCH -> 🚀 Proxy
        var urlTestOnly = new HydratedSubscription
        {
            Id = "sub-ut",
            Name = "AutoOnly",
            Format = "clash",
            Nodes = parsed.Nodes,
            PolicyGroups = [new PolicyGroup { Name = "♻️ 自动选择", Type = "url-test", Members = ["🇭🇰 HK-01", "🇺🇸 US-01"] }],
            ClashRules = ["GEOIP,CN,DIRECT", "MATCH,♻️ 自动选择"]
        };
        var builtUt = CoreConfigBuilder.Build(urlTestOnly, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { UseBuiltinRules = false, BlockQuic = false },
            Selected = "🇺🇸 US-01",
            HasGeoData = true
        });
        Assert.Contains($"MATCH,{AppConstants.ProxyGroup}", builtUt.Rules);
    }

    [Fact]
    public async Task SelectLocalNode_HotReloadsIntoTakeover_AndDeactivateSubscription_SwitchesToPureLocalNodes()
    {
        var dir = Path.Combine(_tempDir, "local-takeover-deactivate");
        var proxyFile = Path.Combine(_tempDir, "local-takeover-proxy.json");
        var emptyBin = Path.Combine(dir, "no-bin");
        await using var apiServer = new LoopbackMockClashApiServer();
        using var ctrl = new DartController(dir, emptyBin, new FileBackedSystemProxyBackend(proxyFile));
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "zh";
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.UseBuiltinRules = false;
            s.BlockQuic = false;
            s.MixedPort = 17896;
            s.ClashApiPort = apiServer.Port;
        });

        var subYaml = """
            proxies:
              - { name: "🇭🇰 HK-01", type: socks5, server: 127.0.0.1, port: 1081 }
              - { name: "🇺🇸 US-01", type: socks5, server: 127.0.0.1, port: 1082 }
            proxy-groups:
              - { name: "🌺 FlowerCloud", type: select, proxies: ["♻️ 自动选择", "🇭🇰 HK-01", "🇺🇸 US-01"] }
              - { name: "♻️ 自动选择", type: url-test, proxies: ["🇭🇰 HK-01", "🇺🇸 US-01"] }
              - { name: "🇺🇸 美国自动", type: url-test, proxies: ["🇺🇸 US-01"] }
              - { name: "🤖 OpenAI", type: select, proxies: ["🇺🇸 美国自动", "🇺🇸 US-01"] }
              - { name: "🎯 全球直连", type: select, proxies: ["DIRECT", "🌺 FlowerCloud"] }
            rules:
              - DOMAIN-SUFFIX,openai.com,🤖 OpenAI
              - DOMAIN-SUFFIX,cn-site.test,🎯 全球直连
              - MATCH,🌺 FlowerCloud
            """;
        var sub = await ctrl.AddSubscriptionAsync("FlowerCloud", subYaml);
        var local1 = await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
        {
            Enabled = true,
            Node = new ProxyNode { Name = "GCP-Tokyo HYBRID", Type = "socks5", Server = "127.0.0.1", Port = 2081 }
        });
        var local2 = await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
        {
            Enabled = true,
            Node = new ProxyNode { Name = "GCP-Osaka H2", Type = "socks5", Server = "127.0.0.1", Port = 2082 }
        });
        await ctrl.SelectNodeAsync(AppConstants.SmartGroup);

        BuiltCoreConfig? lastBuilt = null;
        var hotReloads = 0;
        ctrl.Runtime.StartCoreTestHook = (prep, _) =>
        {
            lastBuilt = prep.Built;
            ctrl.Runtime.ForceCoreRunningForTest = true;
            return Task.CompletedTask;
        };
        ctrl.Runtime.StopCoreTestHook = () =>
        {
            ctrl.Runtime.ForceCoreRunningForTest = false;
            return Task.CompletedTask;
        };
        ctrl.HotReloadTestHook = (_, _, built, _) =>
        {
            hotReloads++;
            lastBuilt = built;
            return Task.FromResult(true);
        };

        // 1. Start on Smart: no takeover yet, OpenAI uses 🤖 OpenAI
        await ctrl.StartCoreAsync();
        Assert.NotNull(lastBuilt);
        Assert.False(lastBuilt!.LocalNodeTakeover);
        Assert.False(ctrl.IsLocalNodeTakeoverActive());
        Assert.Contains("DOMAIN-SUFFIX,openai.com,🤖 OpenAI", lastBuilt.Rules);
        Assert.Equal(0, hotReloads);

        // 2. Switching to Local Node triggers zero-drop hot reload into LocalNodeTakeover
        await ctrl.SelectNodeAsync("GCP-Tokyo HYBRID");
        Assert.Equal(1, hotReloads);
        Assert.True(lastBuilt.LocalNodeTakeover);
        Assert.True(ctrl.IsLocalNodeTakeoverActive());
        Assert.Contains($"DOMAIN-SUFFIX,openai.com,{AppConstants.ProxyGroup}", lastBuilt.Rules);
        Assert.Contains("DOMAIN-SUFFIX,cn-site.test,DIRECT", lastBuilt.Rules);

        var groupsUnderLocal = await ctrl.GetPolicyGroupsViewAsync();
        Assert.Equal(AppConstants.ProxyGroup, groupsUnderLocal.Single(g => g.Name == "🤖 OpenAI").CurrentOutbound);
        Assert.Equal("DIRECT", groupsUnderLocal.Single(g => g.Name == "🎯 全球直连").CurrentOutbound);

        // 3. Switching from one Local Node to another Local Node stays on fast live PUT without redundant hot reload
        await ctrl.SelectNodeAsync("GCP-Osaka H2");
        Assert.Equal(1, hotReloads);
        Assert.True(ctrl.IsLocalNodeTakeoverActive());
        Assert.Equal("GCP-Osaka H2", ctrl.Store.SelectedNode);

        // 4. Switching back to Smart hot-reloads out of takeover, restoring airport sub-group routing
        await ctrl.SelectNodeAsync(AppConstants.SmartGroup);
        Assert.Equal(2, hotReloads);
        Assert.False(lastBuilt.LocalNodeTakeover);
        Assert.False(ctrl.IsLocalNodeTakeoverActive());
        Assert.Contains("DOMAIN-SUFFIX,openai.com,🤖 OpenAI", lastBuilt.Rules);

        // 5. Deactivating active remote subscription switches live core to pure local nodes + built-in rules
        await ctrl.DeactivateSubscriptionAsync();
        Assert.Null(ctrl.Store.ActiveSubId);
        Assert.Equal(AppConstants.CustomOnlyProfileId, ctrl.GetEffectiveActiveProfileId());
        Assert.Equal(3, hotReloads);
        Assert.DoesNotContain("🇭🇰 HK-01", lastBuilt.Yaml);
        Assert.DoesNotContain("🌺 FlowerCloud", lastBuilt.Yaml);
        Assert.Contains("GCP-Tokyo HYBRID", lastBuilt.Yaml);
        Assert.Contains("GCP-Osaka H2", lastBuilt.Yaml);
        Assert.Contains($"MATCH,{AppConstants.ProxyGroup}", lastBuilt.Rules);
        Assert.True(ctrl.Runtime.IsCoreRunning);

        // 6. Re-activating subscription, disabling all local nodes, then deactivating subscription stops core cleanly
        await ctrl.ActivateSubscriptionAsync(sub.Id);
        Assert.Equal(sub.Id, ctrl.Store.ActiveSubId);
        local1.Enabled = false;
        local2.Enabled = false;
        await ctrl.SaveCustomNodeAsync(local1);
        await ctrl.SaveCustomNodeAsync(local2);
        await ctrl.DeactivateSubscriptionAsync();
        Assert.Null(ctrl.Store.ActiveSubId);
        Assert.Null(ctrl.GetEffectiveActiveProfileId());
        Assert.False(ctrl.Runtime.IsCoreRunning);
    }

    private static string ExtractHttpHeader(string rawRequest, string headerName)
    {
        var prefix = headerName + ":";
        foreach (var line in rawRequest.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return line[prefix.Length..].Trim();
        }
        return "";
    }

    private static async Task ServeUserAgentLoopAsync(
        TcpListener listener,
        Func<string, (int Status, string Body)> responder,
        Action<string, int> onServed,
        CancellationToken ct)
    {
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

                        var ua = ExtractHttpHeader(sb.ToString(), "User-Agent");
                        var (status, body) = responder(ua);
                        var bodyBytes = Encoding.UTF8.GetBytes(body);
                        onServed(ua, bodyBytes.Length);
                        var statusText = status == 200 ? "OK" : status == 403 ? "Forbidden" : "Error";
                        var header = $"HTTP/1.1 {status} {statusText}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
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

    [Fact]
    public async Task SubscriptionRefresh_WithSavedPreferredUserAgent_IssuesSingleRequestAndHalvesBytes()
    {
        var linkPayload = string.Join("\n", Enumerable.Range(1, 50)
            .Select(i => $"ss://YWVzLTI1Ni1nY206cGFzc3dvcmQ=@198.51.100.{(i % 250) + 1}:{443 + i}#LinkNode-{i:D3}"));
        var payloadByteLen = Encoding.UTF8.GetByteCount(linkPayload);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-pref-ua-single-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var observedUas = new List<string>();
        long totalBytesSent = 0;

        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serverTask = ServeUserAgentLoopAsync(
                listener,
                _ => (200, linkPayload),
                (ua, bytes) =>
                {
                    lock (observedUas) observedUas.Add(ua);
                    Interlocked.Add(ref totalBytesSent, bytes);
                },
                cts.Token);

            using var ctrl = new DartController(tempRoot);
            var url = $"http://127.0.0.1:{port}/links";

            // Initial import probes 2 Clash UAs before accepting links.
            var added = await ctrl.AddSubscriptionAsync("LinkSub", url, cts.Token);
            Assert.Equal("links", added.Format);
            Assert.Equal(50, added.Nodes.Count);
            Assert.Equal("clash-verge/v2.2.3", added.PreferredUserAgent);
            Assert.Equal(2, observedUas.Count);
            Assert.Equal("clash-verge/v2.2.3", observedUas[0]);
            Assert.Equal("mihomo/1.19.10", observedUas[1]);
            var importBytes = Interlocked.Read(ref totalBytesSent);
            Assert.Equal(payloadByteLen * 2L, importBytes);

            // Reset counters and run steady-state refresh: must issue exactly 1 HTTP GET and half the bytes.
            lock (observedUas) observedUas.Clear();
            Interlocked.Exchange(ref totalBytesSent, 0);

            await ctrl.RefreshSubscriptionAsync(added.Id, cts.Token);
            Assert.Single(observedUas);
            Assert.Equal("clash-verge/v2.2.3", observedUas[0]);
            var refreshBytes = Interlocked.Read(ref totalBytesSent);
            Assert.Equal(payloadByteLen, refreshBytes);
            Assert.Equal(importBytes / 2, refreshBytes);

            var meta = ctrl.Store.GetSubscriptionMetadata(added.Id);
            Assert.NotNull(meta);
            Assert.Equal("clash-verge/v2.2.3", meta!.PreferredUserAgent);
            Assert.Equal("links", meta.Format);

            cts.Cancel();
            listener.Stop();
            await serverTask;
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public async Task SubscriptionImport_InitialLinkResponse_StillProbesSecondUserAgentForClashYaml()
    {
        const string linkPayload = "ss://YWVzLTI1Ni1nY206cGFzc3dvcmQ=@198.51.100.1:443#Link-Fallback";
        const string clashYaml = """
            proxies:
              - name: HK-Clash-Panel
                type: ss
                server: 198.51.100.2
                port: 443
                cipher: aes-256-gcm
                password: secret
            """;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-pref-ua-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var observedUas = new List<string>();

        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serverTask = ServeUserAgentLoopAsync(
                listener,
                ua => ua == "mihomo/1.19.10" ? (200, clashYaml) : (200, linkPayload),
                (ua, _) => { lock (observedUas) observedUas.Add(ua); },
                cts.Token);

            using var ctrl = new DartController(tempRoot);
            var url = $"http://127.0.0.1:{port}/panel";

            // Initial import probes clash-verge/v2.2.3 (links), then mihomo/1.19.10 (Clash YAML).
            var added = await ctrl.AddSubscriptionAsync("PanelSub", url, cts.Token);
            Assert.Equal("clash", added.Format);
            Assert.Single(added.Nodes);
            Assert.Equal("HK-Clash-Panel", added.Nodes[0].Name);
            Assert.Equal("mihomo/1.19.10", added.PreferredUserAgent);
            Assert.Equal(["clash-verge/v2.2.3", "mihomo/1.19.10"], observedUas);

            // Subsequent refresh goes directly to mihomo/1.19.10 in a single request.
            lock (observedUas) observedUas.Clear();
            await ctrl.RefreshSubscriptionAsync(added.Id, cts.Token);
            Assert.Equal(["mihomo/1.19.10"], observedUas);

            cts.Cancel();
            listener.Stop();
            await serverTask;
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public async Task SubscriptionRefresh_PreferredUserAgentHttp403OrEmpty_FallsBackAndUpdatesPreferredUserAgent()
    {
        const string linksV1 = "ss://YWVzLTI1Ni1nY206cGFzc3dvcmQ=@198.51.100.10:443#Node-V1";
        const string linksV2 = "ss://YWVzLTI1Ni1nY206cGFzc3dvcmQ=@198.51.100.11:443#Node-V2";
        const string linksV3 = "ss://YWVzLTI1Ni1nY206cGFzc3dvcmQ=@198.51.100.12:443#Node-V3";

        var mode = 0; // 0 = initial import, 1 = saved UA returns 403, 2 = new saved UA returns empty
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dart-pref-ua-fallback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var observedUas = new List<string>();

        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serverTask = ServeUserAgentLoopAsync(
                listener,
                ua => Volatile.Read(ref mode) switch
                {
                    0 => (200, linksV1),
                    1 => ua == "clash-verge/v2.2.3" ? (403, "blocked")
                        : ua == "ClashMetaForAndroid/2.11.5.Meta" ? (200, linksV2)
                        : (403, "blocked"),
                    _ => ua == "ClashMetaForAndroid/2.11.5.Meta" ? (200, "")
                        : ua == "mihomo/1.19.10" ? (200, linksV3)
                        : (403, "blocked")
                },
                (ua, _) => { lock (observedUas) observedUas.Add(ua); },
                cts.Token);

            using var ctrl = new DartController(tempRoot);
            var url = $"http://127.0.0.1:{port}/fallback";

            var added = await ctrl.AddSubscriptionAsync("FallbackSub", url, cts.Token);
            Assert.Equal("clash-verge/v2.2.3", added.PreferredUserAgent);

            // Case 1: Saved UA returns HTTP 403 -> falls back and commits ClashMetaForAndroid/2.11.5.Meta.
            Volatile.Write(ref mode, 1);
            lock (observedUas) observedUas.Clear();
            await ctrl.RefreshSubscriptionAsync(added.Id, cts.Token);
            Assert.Equal("clash-verge/v2.2.3", observedUas[0]);
            var after403 = ctrl.Store.GetSubscription(added.Id);
            Assert.NotNull(after403);
            Assert.Equal("ClashMetaForAndroid/2.11.5.Meta", after403!.PreferredUserAgent);
            Assert.Equal("Node-V2", after403.Nodes[0].Name);

            // Case 2: New saved UA returns empty content -> falls back and commits mihomo/1.19.10.
            Volatile.Write(ref mode, 2);
            lock (observedUas) observedUas.Clear();
            await ctrl.RefreshSubscriptionAsync(added.Id, cts.Token);
            Assert.Equal("ClashMetaForAndroid/2.11.5.Meta", observedUas[0]);
            var afterEmpty = ctrl.Store.GetSubscription(added.Id);
            Assert.NotNull(afterEmpty);
            Assert.Equal("mihomo/1.19.10", afterEmpty!.PreferredUserAgent);
            Assert.Equal("Node-V3", afterEmpty.Nodes[0].Name);

            cts.Cancel();
            listener.Stop();
            await serverTask;
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }
}
