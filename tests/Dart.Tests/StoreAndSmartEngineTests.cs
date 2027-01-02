using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Services;
using Dart.Core.Smart;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Xunit;

namespace Dart.Tests;

public sealed class StoreAndSmartEngineTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ITestOutputHelper _output;

    public StoreAndSmartEngineTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(AppContext.BaseDirectory, "test-appdata-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void AppStore_PersistsSplitPayloadsAndRecoversFromBackup()
    {
        var store = new AppStore(_tempDir);
        var saved = store.SaveSubscription(new HydratedSubscription
        {
            Id = "profile-alpha",
            Name = "Alpha",
            Url = "https://example.com/sub",
            Format = "links",
            Nodes = [new ProxyNode { Name = "HK 01", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }],
            Raw = "ss://raw-content"
        });

        Assert.Equal("profile-alpha", store.ActiveSubId);
        Assert.Equal(1, saved.NodeCount);

        // Corrupt primary config.json and verify .bak self-healing
        File.WriteAllText(store.ConfigPath, "{corrupt-json!!!");
        var reloaded = new AppStore(_tempDir);
        var hydrated = reloaded.GetSubscription("profile-alpha", includeRaw: true);
        Assert.NotNull(hydrated);
        Assert.Single(hydrated!.Nodes);
        Assert.Equal("ss://raw-content", hydrated.Raw);
    }

    [Fact]
    public void ProfileHistoryAndBackup_RoundTripCleanly()
    {
        var store = new AppStore(_tempDir);
        var history = new ProfileHistoryStore(_tempDir);
        var backups = new BackupService(store, history);

        var v1 = store.SaveSubscription(new HydratedSubscription
        {
            Id = "p1",
            Name = "Airport",
            Nodes = [new ProxyNode { Name = "Node A", Type = "trojan", Server = "a.example.com", Port = 443, Password = "pw1" }],
            Raw = "v1"
        });
        history.Save(v1);
        Assert.True(history.Has("p1"));

        var loadedPrev = history.Load("p1");
        Assert.NotNull(loadedPrev);
        Assert.Equal("Node A", loadedPrev!.Nodes[0].Name);

        var backupFile = Path.Combine(_tempDir, "backup.json");
        backups.ExportBackup(backupFile);

        store.RemoveSubscription("p1");
        Assert.Empty(store.ListSubscriptions());

        var summary = backups.SelectBackupFile(backupFile);
        Assert.Equal(1, summary.Configs);
        Assert.Equal(1, summary.Nodes);

        backups.RestoreSelectedBackup(summary.Token);
        Assert.Single(store.ListSubscriptions());
    }

    [Fact]
    public void SmartSelectionEngine_ProjectsKernelSmartV2TelemetryAndResetsOnContextSwitch()
    {
        var nodes = new List<ProxyNode>
        {
            new() { Name = "HK-01", Type = "vless", Server = "hk1.example.com", Port = 443 },
            new() { Name = "JP-01", Type = "vless", Server = "jp1.example.com", Port = 443 },
            new() { Name = "SG-01", Type = "vless", Server = "sg1.example.com", Port = 443 },
            new() { Name = "US-01", Type = "vless", Server = "us1.example.com", Port = 443 }
        };

        var engine = new SmartSelectionEngine();
        engine.ActivateContext("p1");

        var inspect = new SmartInspectResponse
        {
            Group = AppConstants.SmartGroup,
            Mode = "balanced",
            Preferred = "",
            EgressGeneration = 3,
            Members =
            [
                new SmartMemberTelemetry { Tag = "HK-01", Alive = true, EwmaRttMs = 48, JitterMs = 10, ThroughputKbps = 120_000, FailureRate = 0.0, Samples = 12, Cost = 0.18 },
                new SmartMemberTelemetry { Tag = "JP-01", Alive = true, EwmaRttMs = 190, JitterMs = 25, ThroughputKbps = 45_000, FailureRate = 0.05, Samples = 8, Cost = 0.42 },
                new SmartMemberTelemetry { Tag = "SG-01", Alive = true, EwmaRttMs = 340, JitterMs = 60, ThroughputKbps = 15_000, FailureRate = 0.22, Samples = 5, Cost = 0.71 },
                new SmartMemberTelemetry { Tag = "US-01", Alive = false, EwmaRttMs = 0, UrlTestLatencyMs = 0, FailureRate = 1.0, ConsecutiveFails = 3, Samples = 3, Cost = 9.9 },
            ],
            Buckets = [new SmartBucketBinding { Network = "tcp", Bucket = "example.com", Selected = "HK-01", TtlRemainingMs = 540_000 }],
            Decisions = [new SmartDecisionEntry { Sequence = 1, Timestamp = 1_700_000_000, Group = AppConstants.SmartGroup, Bucket = "example.com", Selected = "HK-01", Reason = "initial" }]
        };
        engine.UpdateFromKernelInspect(inspect);

        var qualities = engine.GetNodeQualities();
        Assert.Equal("excellent", qualities["HK-01"].Level);
        Assert.Equal(48, qualities["HK-01"].DisplayDelay);
        Assert.Equal(120_000, qualities["HK-01"].ThroughputKbps);
        Assert.Equal("good", qualities["JP-01"].Level);
        Assert.Equal("fair", qualities["SG-01"].Level);
        Assert.Equal("offline", qualities["US-01"].Level);
        Assert.Equal(0, qualities["US-01"].Score);
        Assert.False(qualities["US-01"].Alive);
        Assert.Same(inspect, engine.LatestInspect);

        // Switching profile clears stale telemetry from the prior profile
        engine.ActivateContext("p2");
        Assert.Null(engine.LatestInspect);
        Assert.Empty(engine.GetNodeQualities());
        Assert.False(File.Exists(Path.Combine(_tempDir, "smart-model-state.json")));
    }

    [Fact]
    public void UpdateTagComparator_AndRedaction_WorkAsSpecified()
    {
        Assert.True(AppConstants.CompareVersionTags("1.19.29-dart.18", "1.19.29") > 0);
        Assert.True(AppConstants.CompareVersionTags("1.19.29", "1.19.29-alpha.1") > 0);
        Assert.True(AppConstants.CompareVersionTags("1.19.29-dart.18", "1.19.29-dart.4") > 0);

        Assert.Equal("amd64", UpdateService.GetFletchArch(Architecture.X64));
        Assert.Equal("arm64", UpdateService.GetFletchArch(Architecture.Arm64));
        Assert.Equal(("Dart-Setup-win-x64.exe", "Dart-win-x64-Setup.exe"),
            UpdateService.GetAppInstallerAssetNames(Architecture.X64, "3.5.0"));
        Assert.Equal(("Dart-Setup-win-arm64.exe", "Dart-win-arm64-Setup.exe"),
            UpdateService.GetAppInstallerAssetNames(Architecture.Arm64, "3.5.0"));
        Assert.Equal(("Dart-Setup-win-x64-nocore.exe", "Dart-Setup-win-x64.exe"),
            UpdateService.GetAppInstallerAssetNames(Architecture.X64, "3.5.0", preferNoCore: true));
        Assert.Equal(("Dart-Setup-win-arm64-nocore.exe", "Dart-Setup-win-arm64.exe"),
            UpdateService.GetAppInstallerAssetNames(Architecture.Arm64, "3.5.0", preferNoCore: true));
        Assert.Equal(
            ["Dart-Setup-win-x64-nocore.exe", "Dart-Setup-win-x64.exe", "Dart-win-x64-nocore-Setup.exe", "Dart-win-x64-Setup.exe", "Dart-win-Setup.exe", "Dart.Setup.3.5.0.exe"],
            UpdateService.GetAppInstallerCandidates(Architecture.X64, "3.5.0", preferNoCore: true));

        // Verify jsDelivr v1/packages/gh object-array format AND legacy string-array format
        var v1ObjVersions = UpdateService.ExtractJsDelivrVersions("""
            {
              "type": "gh",
              "name": "blakebill/dart",
              "versions": [
                { "version": "1.2.0", "links": { "self": "..." } },
                { "version": "1.0.0", "links": { "self": "..." } }
              ]
            }
            """);
        Assert.Equal(["1.2.0", "1.0.0"], v1ObjVersions);

        var legacyStrVersions = UpdateService.ExtractJsDelivrVersions("""{"versions":["v1.1.0","v1.0.0"]}""");
        Assert.Equal(["v1.1.0", "v1.0.0"], legacyStrVersions);

        var redactStore = new AppStore(Path.Combine(_tempDir, "redact-basic"));
        redactStore.SaveCustomNode(new CustomNodeRecord
        {
            Id = "redact-node-1",
            Enabled = true,
            Node = new ProxyNode { Name = "R1", Type = "trojan", Server = "r1.example", Port = 443, Password = "myTopSecret99" }
        });
        using var redactCore = new CoreManager(redactStore);
        using var redactApi = new ClashApiClient();
        var redactToolbox = new ToolboxService(redactStore, redactCore, redactApi, () => Task.FromResult((new HydratedSubscription(), new BuiltCoreConfig())));

        var rawLog = "Fetched https://user:pw@sub.airport.com/link?token=abcdef1234 with uuid 11111111-2222-3333-4444-555555555555 and secret=inlineSecret77 plus myTopSecret99";
        var redacted = redactToolbox.RedactForExport(rawLog);
        Assert.DoesNotContain("myTopSecret99", redacted);
        Assert.DoesNotContain("inlineSecret77", redacted);
        Assert.DoesNotContain("user:pw", redacted);
        Assert.DoesNotContain("abcdef1234", redacted);
        Assert.DoesNotContain("11111111-2222-3333-4444-555555555555", redacted);
        Assert.Contains("<uuid>", redacted);
        Assert.Contains("<redacted>", redacted);
    }

    [Fact]
    public void AppStore_LoadsLegacyElectronConfigAndPayloadsWithoutDataLoss()
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, "profiles"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "remote-rules"));

        var legacyConfig = """
            {
              "schemaVersion": 4,
              "activeSub": "legacy-1",
              "selected": "🧠 Smart",
              "lastRunning": null,
              "managedNodeOverride": { "name": "HK Legacy 01", "group": "🧠 Smart" },
              "geoUpdatedAt_mihomo": null,
              "geoAttemptedAt_mihomo": 1700000000123.8,
              "ownedSystemProxyRestore": {
                "ownedServer": "127.0.0.1:7890",
                "enable": { "exists": true, "value": 0 },
                "server": { "exists": false, "value": null },
                "override": { "exists": true, "value": "<local>" }
              },
              "settings": {
                "mixedPort": "7890",
                "clashApiPort": 9090,
                "silentStart": 0,
                "enableIpv6": "true",
                "theme": "dark",
                "language": "zh"
              },
              "subscriptions": [
                {
                  "id": "legacy-1",
                  "name": "Electron Sub",
                  "url": "https://example.com/clash.yaml",
                  "format": "clash",
                  "autoUpdateMinutes": null,
                  "updateViaProxy": 1,
                  "autoUpdateLastAttemptAt": null,
                  "updatedAt": 1735689600000.0,
                  "nodeCount": 1,
                  "providerCount": null,
                  "dataFile": "legacy-1.json"
                }
              ],
              "customRuleSets": [
                {
                  "id": "crs-1",
                  "name": "Legacy RuleSet",
                  "url": "https://example.com/rules.txt",
                  "target": "direct",
                  "enabled": true,
                  "count": 1,
                  "payloadFile": "crs-1.json"
                }
              ]
            }
            """;

        var legacyProfilePayload = """
            {
              "nodes": [
                {
                  "name": "HK Legacy 01",
                  "type": "hysteria2",
                  "server": "hk.example.com",
                  "port": "443",
                  "password": 123456,
                  "up": 100,
                  "down": 500,
                  "tls": 1
                }
              ],
              "policyGroups": [
                {
                  "name": "Media",
                  "type": "url-test",
                  "members": ["HK Legacy 01", "DIRECT"],
                  "interval": "5m",
                  "lazy": "1",
                  "expectedStatus": 204
                }
              ],
              "clashRules": [
                "DOMAIN-SUFFIX,youtube.com,Media",
                "AND,((NETWORK,UDP),(DST-PORT,443)),REJECT",
                "DOMAIN-SUFFIX,cn,DIRECT",
                { "ignoredObject": true },
                "MATCH,🚀 Proxy"
              ]
            }
            """;

        var legacyRulePayload = """
            {
              "rules": ["DOMAIN-SUFFIX,cn,DIRECT"]
            }
            """;

        // Simulate quarantined config.json.corrupt-* recovery as well
        File.WriteAllText(Path.Combine(_tempDir, "config.json.corrupt-999-deadbeef"), legacyConfig);
        File.WriteAllText(Path.Combine(_tempDir, "profiles", "legacy-1.json"), legacyProfilePayload);
        File.WriteAllText(Path.Combine(_tempDir, "remote-rules", "crs-1.json"), legacyRulePayload);

        var store = new AppStore(_tempDir);
        Assert.Equal("legacy-1", store.ActiveSubId);
        Assert.Equal("HK Legacy 01", store.GetNodeOverride()?.Name);

        var sub = store.GetSubscription("legacy-1");
        Assert.NotNull(sub);
        Assert.Single(sub!.Nodes);
        Assert.Equal("123456", sub.Nodes[0].Password);
        Assert.True(sub.Nodes[0].Tls);
        Assert.Equal(300, sub.PolicyGroups[0].Interval);
        Assert.True(sub.PolicyGroups[0].Lazy);
        Assert.Equal("204", sub.PolicyGroups[0].ExpectedStatus);
        Assert.Equal(4, sub.ClashRules.Count);
        Assert.Contains("AND,((NETWORK,UDP),(DST-PORT,443)),REJECT", sub.ClashRules);
        Assert.Contains("DOMAIN-SUFFIX,cn,DIRECT", sub.ClashRules);

        // Verify in-memory CloneHydrated isolation
        sub.Nodes[0].Name = "Mutated Caller Copy";
        var subAgain = store.GetSubscription("legacy-1");
        Assert.Equal("HK Legacy 01", subAgain!.Nodes[0].Name);

        var crs = store.GetCustomRuleSet("crs-1");
        Assert.NotNull(crs);
        Assert.Single(crs!.Rules);
        Assert.Equal("DOMAIN-SUFFIX,cn,DIRECT", crs.Rules[0]);
    }

    [Fact]
    public void AutoLaunchService_BuildTaskXml_PassesHiddenOnlyWhenSilentStartEnabled()
    {
        // Verify login auto-start XML passes --hidden only when SilentStart is enabled
        var silentXml = AutoLaunchService.BuildTaskXml(@"C:\App\Dart.exe", silent: true, elevated: false);
        var normalXml = AutoLaunchService.BuildTaskXml(@"C:\App\Dart.exe", silent: false, elevated: false);
        Assert.Contains("<Arguments>--hidden</Arguments>", silentXml);
        Assert.DoesNotContain("--hidden", normalXml);
    }

    [Fact]
    public void AuditFixes_OverflowClampAndNodeFingerprint()
    {
        // 1. Large float values in subscription-userinfo & FlexibleInt64Converter clamp to long.MaxValue (not long.MinValue)
        var ui = Dart.Core.Parsers.SubscriptionService.ParseSubscriptionUserInfo("upload=1e30; download=0; total=9999999999999999999999");
        Assert.NotNull(ui);
        Assert.Equal(long.MaxValue, ui!.Upload);
        Assert.Equal(long.MaxValue, ui.Total);

        var largeIdx = System.Text.Json.JsonSerializer.Deserialize(
            """{"geoUpdatedAt_mihomo": 1e30}""",
            Dart.Core.Serialization.DartJsonContext.Default.AppStoreIndex);
        Assert.NotNull(largeIdx);
        Assert.Equal(long.MaxValue, largeIdx!.GeoUpdatedAt);

        // 3. NodeFingerprint ignores rawProxy["name"] across node renames
        var parsedA = Dart.Core.Parsers.ClashYamlParser.Parse("""
            proxies:
              - name: Old Name
                type: ss
                server: hk.example.com
                port: 8388
                cipher: aes-256-gcm
                password: secret
            """);
        var parsedB = Dart.Core.Parsers.ClashYamlParser.Parse("""
            proxies:
              - name: Renamed Node
                type: ss
                server: hk.example.com
                port: 8388
                cipher: aes-256-gcm
                password: secret
            """);
        Assert.Equal(ModelFingerprints.NodeFingerprint(parsedA.Nodes[0]), ModelFingerprints.NodeFingerprint(parsedB.Nodes[0]));
    }

    [Fact]
    public void DeepAudit_StoreNoCorruptResurrection_SmartNullSanitization_AndQuotedTaskXml()
    {
        // 1. Intentionally deleting all subscriptions must NOT resurrect an old config.json.corrupt-* file
        var dir = Path.Combine(_tempDir, "no-corrupt-resurrect");
        Directory.CreateDirectory(dir);
        var store = new AppStore(dir);
        var saved = store.SaveSubscription(new HydratedSubscription
        {
            Name = "Temp Sub",
            Nodes = [new ProxyNode { Name = "N1", Type = "ss", Server = "1.1.1.1", Port = 8388 }]
        });
        File.WriteAllText(Path.Combine(dir, "config.json.corrupt-12345"), """
            {
              "schemaVersion": 2,
              "subscriptions": [
                { "id": "ghost", "name": "Ghost Sub", "nodeCount": 1 }
              ]
            }
            """);
        store.RemoveSubscription(saved.Id);
        Assert.Empty(store.ListSubscriptions());

        var reloaded = new AppStore(dir);
        Assert.Empty(reloaded.ListSubscriptions());

        // 2. Proxy ownership getter returns a cloned snapshot
        reloaded.SetSystemProxyOwnership("127.0.0.1:7890", new ProxyRegistrySnapshot
        {
            OwnedServer = "127.0.0.1:7890",
            Enable = new ProxyRegistryValue { Exists = true, Value = "1" },
            Server = new ProxyRegistryValue { Exists = true, Value = "10.0.0.1:8080" }
        });
        var (_, snap1) = reloaded.GetSystemProxyOwnership();
        Assert.NotNull(snap1);
        snap1!.Server.Value = "mutated";
        var (_, snap2) = reloaded.GetSystemProxyOwnership();
        Assert.Equal("10.0.0.1:8080", snap2!.Server.Value);

        // 3. SmartSelectionEngine safely ignores legacy smart-model-state.json and maps kernel inspect snapshots
        var smartDir = Path.Combine(_tempDir, "smart-null-sub");
        Directory.CreateDirectory(smartDir);
        File.WriteAllText(Path.Combine(smartDir, "smart-model-state.json"), """
            {
              "version": 1,
              "contexts": {
                "ctx1": {
                  "savedAt": 1000,
                  "networkKey": null,
                  "identities": null,
                  "networkContexts": null,
                  "nodes": {
                    "N1": { "identity": null, "tcp": null, "udp": null, "handshake": null, "firstByte": null, "routeChange": null }
                  }
                }
              }
            }
            """);
        var engine = new SmartSelectionEngine();
        engine.ActivateContext("sub1");
        engine.UpdateFromKernelInspect(new SmartInspectResponse
        {
            Group = AppConstants.SmartGroup,
            Members = [new SmartMemberTelemetry { Tag = "N1", Alive = true, EwmaRttMs = 42, Samples = 4 }]
        });
        Assert.NotEmpty(engine.GetNodeQualities());

        // 4. AutoLaunchService produces valid XML and quotes executable paths containing spaces
        var spacedXml = AutoLaunchService.BuildTaskXml(@"C:\Program Files\Dart\Dart.exe", silent: false, elevated: false);
        Assert.Contains("<Command>&quot;C:\\Program Files\\Dart\\Dart.exe&quot;</Command>", spacedXml);
        var parsedXml = System.Xml.Linq.XDocument.Parse(spacedXml);
        var cmdEl = parsedXml.Descendants().First(e => e.Name.LocalName == "Command");
        Assert.Equal("\"C:\\Program Files\\Dart\\Dart.exe\"", cmdEl.Value);
    }

    [Fact]
    public async Task ElevatedTunHelper_DetectsSwitchResolvesSubnetAndRunsPipeProtocol()
    {
        Assert.True(Dart.Core.Runtime.ElevatedTunHelperServer.IsHelperInvocation(["--tun-helper", "--parent-pid", "123"]));
        Assert.False(Dart.Core.Runtime.ElevatedTunHelperServer.IsHelperInvocation(["--hidden"]));

        var (tunCidr, fakeRange) = TunAdapterService.ResolveAvailableTunSubnet();
        Assert.EndsWith(".1/30", tunCidr);
        Assert.EndsWith(".1/16", fakeRange);
        Assert.StartsWith("198.1", tunCidr);

        // End-to-end NamedPipe server/client roundtrip (AUTH -> PING/PONG -> STOP/STOPPED -> QUIT/BYE)
        var pipeName = "DartTunHelperTest_" + Guid.NewGuid().ToString("N")[..12];
        var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var authFile = Path.Combine(_tempDir, "helper-auth.tmp");
        await File.WriteAllTextAsync(authFile, token);

        var serverTask = Task.Run(() => Dart.Core.Runtime.ElevatedTunHelperServer.Run([
            "--tun-helper",
            "--parent-pid", Environment.ProcessId.ToString(),
            "--pipe", pipeName,
            "--auth-file", authFile
        ]));

        using var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        using var reader = new StreamReader(client, System.Text.Encoding.UTF8, false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(client, new System.Text.UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };

        await writer.WriteLineAsync("AUTH " + token);
        Assert.Equal("OK", await reader.ReadLineAsync());
        Assert.False(File.Exists(authFile)); // Token file deleted immediately after read

        await writer.WriteLineAsync("PING");
        Assert.Equal("PONG", await reader.ReadLineAsync());

        await writer.WriteLineAsync("STOP");
        Assert.Equal("STOPPED", await reader.ReadLineAsync());

        await writer.WriteLineAsync("QUIT");
        Assert.Equal("BYE", await reader.ReadLineAsync());

        var exitCode = await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void DartTunService_ValidatesCommandsDaclRequestsAndDeterministicWintunGuids()
    {
        Assert.True(Dart.Core.Runtime.ElevatedTunHelperServer.IsHelperInvocation(["--tun-service", "--owner-sid", "S-1-5-18"]));
        Assert.True(Dart.Core.Runtime.ElevatedTunHelperServer.IsHelperInvocation(["--install-tun-service", "--owner-sid", "S-1-5-18"]));
        Assert.True(Dart.Core.Runtime.ElevatedTunHelperServer.IsHelperInvocation(["--uninstall-tun-service"]));

        const string sampleSid = "S-1-5-21-3266880258-35627862-1035215717-1000";
        var pipeName = Dart.Core.Runtime.ElevatedTunHelperServer.BuildServicePipeName(sampleSid);
        Assert.StartsWith("DartTunService_", pipeName);
        Assert.Equal(pipeName, Dart.Core.Runtime.ElevatedTunHelperServer.BuildServicePipeName(sampleSid.ToLowerInvariant()));

        var cmd = Dart.Core.Runtime.ElevatedTunHelperServer.BuildServiceBinaryCommand(@"C:\Program Files\Dart\Dart.exe", sampleSid);
        Assert.Equal($"\"C:\\Program Files\\Dart\\Dart.exe\" --tun-service --owner-sid \"{sampleSid}\"", cmd);

        var sddl = Dart.Core.Runtime.ElevatedTunHelperServer.BuildServiceDaclSddl(sampleSid);
        Assert.Contains("(A;;GA;;;SY)", sddl);
        Assert.Contains("(A;;GA;;;BA)", sddl);
        Assert.Contains($"(A;;CCLCRPWPRC;;;{sampleSid})", sddl);
        Assert.ThrowsAny<ArgumentException>(() => Dart.Core.Runtime.ElevatedTunHelperServer.BuildServiceDaclSddl("invalid-sid;injection"));

        // Deterministic Wintun GUIDs must match sing-tun generateGUIDByDeviceName (MD5("wintun" + name))
        Assert.Equal(Guid.Parse("0852f836-7a45-8746-4072-f9274bc31c13"), TunAdapterService.ComputeDeterministicWintunGuid("Dart TUN"));
        Assert.Equal(Guid.Parse("5045daf9-0d65-77bd-295f-b44f15309704"), TunAdapterService.ComputeDeterministicWintunGuid("Dart"));

        // Request path validation blocks retired/arbitrary executables and out-of-directory configs
        var rtDir = Path.Combine(_tempDir, "runtime");
        var coreDir = Path.Combine(rtDir, "core");
        Directory.CreateDirectory(coreDir);
        var validBin = Path.Combine(coreDir, AppConstants.FletchBinaryName);
        var validCfg = Path.Combine(coreDir, "config.yaml");
        var retiredBin = Path.Combine(coreDir, "mihomo.exe");
        var evilBin = Path.Combine(coreDir, "cmd.exe");
        var outsideCfg = Path.Combine(rtDir, "config.yaml");
        File.WriteAllText(validBin, "stub");
        File.WriteAllText(validCfg, "mixed-port: 7890");
        File.WriteAllText(retiredBin, "stub");
        File.WriteAllText(evilBin, "stub");
        File.WriteAllText(outsideCfg, "mixed-port: 7890");

        Assert.True(Dart.Core.Runtime.ElevatedTunHelperServer.ValidateStartRequest(new Dart.Core.Models.TunHelperStartRequest
        {
            BinPath = validBin,
            ConfigYamlPath = validCfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, out _));

        Assert.False(Dart.Core.Runtime.ElevatedTunHelperServer.ValidateStartRequest(new Dart.Core.Models.TunHelperStartRequest
        {
            BinPath = retiredBin,
            ConfigYamlPath = validCfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, out _));

        Assert.False(Dart.Core.Runtime.ElevatedTunHelperServer.ValidateStartRequest(new Dart.Core.Models.TunHelperStartRequest
        {
            BinPath = evilBin,
            ConfigYamlPath = validCfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, out _));

        Assert.False(Dart.Core.Runtime.ElevatedTunHelperServer.ValidateStartRequest(new Dart.Core.Models.TunHelperStartRequest
        {
            BinPath = validBin,
            ConfigYamlPath = outsideCfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, out _));
    }

    [Fact]
    public async Task DartTunService_NamedPipeIdentityVerificationSucceedsAfterFirstRead()
    {
        var currentSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        Assert.False(string.IsNullOrWhiteSpace(currentSid));

        var pipeName = $"DartTunTest_{Guid.NewGuid():N}";
        using var server = new System.IO.Pipes.NamedPipeServerStream(
            pipeName,
            System.IO.Pipes.PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            System.IO.Pipes.PipeTransmissionMode.Byte,
            System.IO.Pipes.PipeOptions.Asynchronous);

        var procGate = new Lock();
        var serverTask = Task.Run(async () =>
        {
            using var acceptCts = new CancellationTokenSource(5000);
            await server.WaitForConnectionAsync(acceptCts.Token);
            return await Dart.Core.Runtime.ElevatedTunHelperServer.ServeConnectedClientAsync(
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

        using var client = new System.IO.Pipes.NamedPipeClientStream(
            ".",
            pipeName,
            System.IO.Pipes.PipeDirection.InOut,
            System.IO.Pipes.PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);

        using var writer = new StreamWriter(client, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, new System.Text.UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);

        await writer.WriteLineAsync("PING");
        var pong = await reader.ReadLineAsync();
        Assert.Equal("PONG", pong);

        await writer.WriteLineAsync("QUIT");
        var bye = await reader.ReadLineAsync();
        Assert.Equal("BYE", bye);

        var (explicitQuit, authorized) = await serverTask;
        Assert.True(authorized);
        Assert.True(explicitQuit);
    }

    [Fact]
    public async Task TunSubnetFallback_AvoidsFakeIpOverlap_AndSyncConfigUpdatesProtectedWorkdir()
    {
        static uint ParseNet(string cidr)
        {
            var parts = cidr.Split('/');
            var b = System.Net.IPAddress.Parse(parts[0]).GetAddressBytes();
            var raw = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
            var pfx = int.Parse(parts[1]);
            return pfx == 0 ? 0u : raw & (uint.MaxValue << (32 - pfx));
        }

        var cases = new (bool U18, bool U19, int Mask, bool U100, string ExpTun, string ExpFake)[]
        {
            (false, false, 0, false, "198.18.0.1/30", "198.18.0.1/16"),
            (true, false, 0, false, "198.19.0.1/30", "198.19.0.1/16"),
            (true, true, 0b0001, false, "198.19.64.1/30", "198.19.64.1/18"),
            (true, true, 0b0011, false, "198.19.128.1/30", "198.19.128.1/18"),
            (true, true, 0b0111, false, "198.19.192.1/30", "198.19.192.1/18"),
            (true, true, 0b1111, false, "100.127.0.1/30", "100.127.0.1/16")
        };
        foreach (var c in cases)
        {
            var (tun, fake) = TunAdapterService.ChooseTunSubnet(c.U18, c.U19, c.Mask, c.U100);
            Assert.Equal((c.ExpTun, c.ExpFake), (tun, fake));
            // Adapter /30 sits at offset 0..3 of fakeIpRange, outside FakeIpPool's b+4..broadcast-1 range
            Assert.Equal(ParseNet(fake), ParseNet(tun));
        }

        // Verify SYNC_CONFIG updates protected workdir\config.yaml and rejects unsafe configs
        var currentSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value!;
        var rtDir = Path.Combine(_tempDir, "sync-rt");
        var coreDir = Path.Combine(rtDir, "core");
        var pinnedDir = Path.Combine(_tempDir, "sync-pinned");
        Directory.CreateDirectory(coreDir);
        Directory.CreateDirectory(pinnedDir);
        var pinnedBin = Path.Combine(pinnedDir, AppConstants.FletchBinaryName);
        var cfgPath = Path.Combine(coreDir, "config.yaml");
        var outsideCfg = Path.Combine(rtDir, "outside.yaml");
        await File.WriteAllTextAsync(pinnedBin, "stub");
        await File.WriteAllTextAsync(cfgPath, "mixed-port: 27890\nmode: rule\n");
        await File.WriteAllTextAsync(outsideCfg, "mixed-port: 27890\n");

        var pipeName = $"DartTunSync_{Guid.NewGuid():N}";
        using var server = new System.IO.Pipes.NamedPipeServerStream(
            pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            using var acceptCts = new CancellationTokenSource(5000);
            await server.WaitForConnectionAsync(acceptCts.Token);
            return await Dart.Core.Runtime.ElevatedTunHelperServer.ServeConnectedClientAsync(
                server, null, currentSid, 0, new Lock(), () => null, _ => { }, () => Task.CompletedTask,
                acceptCts.Token, pinnedCorePath: pinnedBin);
        });

        using var client = new System.IO.Pipes.NamedPipeClientStream(
            ".", pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        using var writer = new StreamWriter(client, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, new System.Text.UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);

        static string EncodeReq(string bin, string cfg, string cDir, string rDir) =>
            Convert.ToBase64String(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new Dart.Core.Models.TunHelperStartRequest
                {
                    BinPath = bin, ConfigYamlPath = cfg, CoreDataDirectory = cDir, RuntimeDirectory = rDir, EnableTun = true
                },
                Dart.Core.Serialization.DartJsonContext.Compact.TunHelperStartRequest));

        await writer.WriteLineAsync("SYNC_CONFIG " + EncodeReq(pinnedBin, cfgPath, coreDir, rtDir));
        Assert.Equal("OK", await reader.ReadLineAsync());
        var syncedCfg = Path.Combine(pinnedDir, "workdir", "config.yaml");
        Assert.True(File.Exists(syncedCfg));
        Assert.Contains("mixed-port: 27890", await File.ReadAllTextAsync(syncedCfg));

        // Prohibited key must be rejected without modifying synced config.yaml
        await File.WriteAllTextAsync(cfgPath, "mixed-port: 27891\nexternal-ui: evil-ui\n");
        await writer.WriteLineAsync("SYNC_CONFIG " + EncodeReq(pinnedBin, cfgPath, coreDir, rtDir));
        Assert.StartsWith("ERR ", await reader.ReadLineAsync() ?? "");
        Assert.Contains("mixed-port: 27890", await File.ReadAllTextAsync(syncedCfg));

        // Out-of-directory config path must be rejected
        await writer.WriteLineAsync("SYNC_CONFIG " + EncodeReq(pinnedBin, outsideCfg, coreDir, rtDir));
        Assert.StartsWith("ERR ", await reader.ReadLineAsync() ?? "");

        await writer.WriteLineAsync("QUIT");
        Assert.Equal("BYE", await reader.ReadLineAsync());
        await serverTask;
    }

    [Fact]
    public void UwpLoopback_NativeSidMarshallingAndQueryWorkWithoutChildProcesses()
    {
        const string sampleSid = "S-1-15-2-2551677095-2355568638-4209445997-2436930744-3692183382-387691378-1866284433";
        var parsed = UwpLoopbackService.ParseValidAppContainerSids([
            "  " + sampleSid + "  ",
            sampleSid.ToLowerInvariant(),
            "S-1-5-18", // not an AppContainer SID
            "not-a-sid",
            "S-1-15-2-99999999999999999999999999999999" // sub-authority overflow
        ]);

        Assert.Single(parsed);
        Assert.Equal(sampleSid, parsed[0].Sid, ignoreCase: true);

        var roundTripped = new System.Security.Principal.SecurityIdentifier(parsed[0].BinarySid, 0);
        Assert.Equal(sampleSid, roundTripped.Value, ignoreCase: true);

        // Live FirewallAPI NetworkIsolationGetAppContainerConfig read succeeds without spawning CheckNetIsolation.exe
        var currentExempt = UwpLoopbackService.QueryExemptSidsNative();
        Assert.NotNull(currentExempt);
    }

    [Fact]
    public void AutoLaunch_TaskSchedulerCom_RoundTripsRegisterQueryUpdateAndDelete()
    {
        var testTaskName = $"Dart-Test-AutoStart-{Guid.NewGuid():N}";
        var exeA = @"C:\Program Files\Dart\Dart.exe";
        var exeB = @"D:\Portable Apps\Dart\Dart.exe";

        try
        {
            Assert.False(TaskSchedulerCom.TaskExists(testTaskName));

            var xmlA = AutoLaunchService.BuildTaskXml(exeA, silent: true, elevated: false);
            var hrCreate = TaskSchedulerCom.RegisterTask(testTaskName, xmlA);
            Assert.True(hrCreate >= 0, $"TaskSchedulerCom.RegisterTask failed with HRESULT 0x{hrCreate:X8}");
            Assert.True(TaskSchedulerCom.TaskExists(testTaskName));
            Assert.True(AutoLaunchService.TaskMatchesCurrent(testTaskName, exeA, silent: true, elevated: false));
            Assert.False(AutoLaunchService.TaskMatchesCurrent(testTaskName, exeA, silent: false, elevated: false));
            Assert.False(AutoLaunchService.TaskMatchesCurrent(testTaskName, exeB, silent: true, elevated: false));

            // Update in-place via TASK_CREATE_OR_UPDATE
            var xmlB = AutoLaunchService.BuildTaskXml(exeB, silent: false, elevated: false);
            var hrUpdate = TaskSchedulerCom.RegisterTask(testTaskName, xmlB);
            Assert.True(hrUpdate >= 0, $"TaskSchedulerCom.RegisterTask update failed with HRESULT 0x{hrUpdate:X8}");
            Assert.True(AutoLaunchService.TaskMatchesCurrent(testTaskName, exeB, silent: false, elevated: false));

            var hrDelete = TaskSchedulerCom.DeleteTask(testTaskName);
            Assert.True(hrDelete >= 0, $"TaskSchedulerCom.DeleteTask failed with HRESULT 0x{hrDelete:X8}");
            Assert.False(TaskSchedulerCom.TaskExists(testTaskName));
        }
        finally
        {
            TaskSchedulerCom.DeleteTask(testTaskName);
        }
    }

    [Fact]
    public void ShellFileDialogCom_InstantiatesAndConfiguresOpenAndSaveDialogs()
    {
        var openOk = ShellFileDialogCom.ProbeDialogConfiguration(
            isSave: false,
            suggestedFileName: null,
            defaultExtension: "yaml",
            filters: [("Supported Files (*.yaml;*.yml)", "*.yaml;*.yml"), ("All Files (*.*)", "*.*")]);
        Assert.True(openOk);

        var saveOk = ShellFileDialogCom.ProbeDialogConfiguration(
            isSave: true,
            suggestedFileName: "Dart-backup-20261128.json",
            defaultExtension: "json",
            filters: [("Dart Backup (*.json)", "*.json"), ("All Files (*.*)", "*.*")]);
        Assert.True(saveOk);
    }

    [Fact]
    public void BoostAudit_DartTunServicePinningAndProtectedDirectoryAclWork()
    {
        var rtDir = Path.Combine(_tempDir, "svc-rt");
        var coreDir = Path.Combine(rtDir, "core");
        var pinnedDir = Path.Combine(_tempDir, "protected-svc");
        Directory.CreateDirectory(coreDir);
        Directory.CreateDirectory(pinnedDir);

        var cfg = Path.Combine(coreDir, "config.yaml");
        var pinnedFletch = Path.Combine(pinnedDir, AppConstants.FletchBinaryName);
        var pinnedMihomo = Path.Combine(pinnedDir, "mihomo.exe");
        var clientEvil = Path.Combine(coreDir, "evil.exe");
        File.WriteAllText(cfg, "mixed-port: 7890");
        File.WriteAllText(pinnedFletch, "pinned-stub");
        File.WriteAllText(pinnedMihomo, "retired-stub");
        File.WriteAllText(clientEvil, "evil-stub");

        // In LocalSystem service mode (pinnedCorePath set), client BinPath is ignored and pinned fletch.exe is validated
        Assert.True(ElevatedTunHelperServer.ValidateStartRequest(new TunHelperStartRequest
        {
            BinPath = clientEvil,
            ConfigYamlPath = cfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, pinnedFletch, out _));

        // Retired mihomo.exe and non-permitted pinned paths must be rejected
        Assert.False(ElevatedTunHelperServer.ValidateStartRequest(new TunHelperStartRequest
        {
            BinPath = pinnedFletch,
            ConfigYamlPath = cfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, pinnedMihomo, out _));

        var badPinned = Path.Combine(pinnedDir, "cmd.exe");
        File.WriteAllText(badPinned, "stub");
        Assert.False(ElevatedTunHelperServer.ValidateStartRequest(new TunHelperStartRequest
        {
            BinPath = pinnedFletch,
            ConfigYamlPath = cfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, badPinned, out _));

        // Protected directory ACL must disable inheritance and grant only SY/BA FullControl and Users ReadAndExecute
        var sec = ElevatedTunHelperServer.BuildProtectedDirectorySecurity();
        Assert.True(sec.AreAccessRulesProtected);
        var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>()
            .ToList();
        Assert.Equal(3, rules.Count);
        Assert.Contains(rules, r => r.IdentityReference.Value == "S-1-5-18" && r.FileSystemRights.HasFlag(System.Security.AccessControl.FileSystemRights.FullControl));
        Assert.Contains(rules, r => r.IdentityReference.Value == "S-1-5-32-544" && r.FileSystemRights.HasFlag(System.Security.AccessControl.FileSystemRights.FullControl));
        Assert.Contains(rules, r => r.IdentityReference.Value == "S-1-5-32-545" && !r.FileSystemRights.HasFlag(System.Security.AccessControl.FileSystemRights.Write));
    }

    [Fact]
    public void BoostAudit_StoreDoubleCorruptRecoveryNullSanitizationAndBackupValidation()
    {
        // 1. Double-corrupt with older valid config.json.corrupt-* recovers older valid backup instead of newly moved bad file
        var recDir = Path.Combine(_tempDir, "double-corrupt-rec");
        Directory.CreateDirectory(recDir);
        var olderValid = Path.Combine(recDir, "config.json.corrupt-older-valid");
        File.WriteAllText(olderValid, """
            {
              "schemaVersion": 4,
              "subscriptions": [
                { "id": "sub-older", "name": "Recovered Older", "nodes": [ { "name": "N1", "type": "ss", "server": "1.1.1.1", "port": 8388 } ] }
              ]
            }
            """);
        File.SetLastWriteTimeUtc(olderValid, DateTime.UtcNow.AddMinutes(-5));
        File.WriteAllText(Path.Combine(recDir, "config.json"), "{broken");
        File.WriteAllText(Path.Combine(recDir, "config.json.bak"), "{also-broken");

        var recStore = new AppStore(recDir);
        Assert.Single(recStore.ListSubscriptions());
        Assert.Equal("sub-older", recStore.ListSubscriptions()[0].Id);

        // 2. Double-corrupt with NO valid backup preserves .payload-recovery-needed & surviving profiles across Startup #2
        var keepDir = Path.Combine(_tempDir, "double-corrupt-keep");
        Directory.CreateDirectory(Path.Combine(keepDir, "profiles"));
        File.WriteAllText(Path.Combine(keepDir, "profiles", "victim.json"), """{"nodes":[]}""");
        File.WriteAllText(Path.Combine(keepDir, "config.json"), "{broken");
        File.WriteAllText(Path.Combine(keepDir, "config.json.bak"), "{also-broken");

        _ = new AppStore(keepDir);
        Assert.True(File.Exists(Path.Combine(keepDir, ".payload-recovery-needed")));
        _ = new AppStore(keepDir); // Startup #2 must NOT delete surviving payload
        Assert.True(File.Exists(Path.Combine(keepDir, "profiles", "victim.json")));

        // 3. Null entries & invalid non-empty DNS/TestUrl never crash or lock out UpdateSettings
        var nullDir = Path.Combine(_tempDir, "null-sanitize");
        Directory.CreateDirectory(Path.Combine(nullDir, "profiles"));
        File.WriteAllText(Path.Combine(nullDir, "profiles", "p-null.json"), """{"nodes":null,"policyGroups":null,"clashRules":null}""");
        File.WriteAllText(Path.Combine(nullDir, "config.json"), """
            {
              "schemaVersion": 4,
              "settings": { "dnsRemote": "not-a-dns", "dnsLocal": "bad dns", "testUrl": "ftp://invalid" },
              "ownedSystemProxyRestore": { "ownedServer": "127.0.0.1:7890", "enable": null, "server": null, "override": null },
              "subscriptions": [ null, { "id": "p-null", "name": "Null Payload", "dataFile": "p-null.json" } ],
              "customRuleSets": [ null ],
              "localRules": [ null ]
            }
            """);
        var nullStore = new AppStore(nullDir);
        Assert.Empty(nullStore.ListLocalRules());
        var updated = nullStore.UpdateSettings(s => s.Theme = "dark");
        Assert.Equal("dark", updated.Theme);
        Assert.Equal(AppConstants.DefaultDnsRemote, updated.DnsRemote);
        Assert.Equal(AppConstants.DefaultTestUrl, updated.TestUrl);
        Assert.NotNull(nullStore.GetSystemProxyOwnership().Restore);
        var hydratedNull = nullStore.GetSubscription("p-null");
        Assert.NotNull(hydratedNull);
        Assert.Empty(hydratedNull!.Nodes);

        // 4. BackupService rejects null collections/elements with InvalidDataException (not NullReferenceException)
        var badBackup = Path.Combine(_tempDir, "bad-null-backup.json");
        File.WriteAllText(badBackup, """{"kind":"dart-network-control-backup","schemaVersion":1,"data":{"subscriptions":[null],"customRuleSets":[],"localRules":[]}}""");
        Assert.Throws<InvalidDataException>(() => BackupService.LoadAndValidateBackup(badBackup));

        // 5. SmartSelectionEngine removes null context/networkContext dictionary entries instead of crashing later
        var smartNullDir = Path.Combine(_tempDir, "smart-null-ctx");
        Directory.CreateDirectory(smartNullDir);
        File.WriteAllText(Path.Combine(smartNullDir, "smart-model-state.json"), """
            {
              "version": 1,
              "contexts": {
                "dead": null,
                "live": { "savedAt": 1000, "networkContexts": { "badNet": null } }
              }
            }
            """);
        var smart = new SmartSelectionEngine();
        smart.ActivateContext("sub-x");
    }

    [Fact]
    public async Task BoostAudit_EmptyClashRuleSetStalledBodyTimeoutAndTopLevelYamlStrings()
    {
        // 1. Empty remote Clash (proxies: []) is rejected by ParseContent
        var emptyClash = Dart.Core.Parsers.SubscriptionService.ParseContent("""
            proxies: []
            proxy-groups: []
            rules:
              - MATCH,DIRECT
            """);
        Assert.Equal("unknown", emptyClash.Format);

        // 2. Top-level numeric AlwaysStringYamlKeys remain JSON strings
        var parsedTop = Dart.Core.Parsers.ClashYamlParser.Parse("""
            proxies:
              - name: 001234
                type: hysteria2
                server: 1.2.3.4
                port: 443
                password: 123456
                auth-str: 998877
            """);
        Assert.Single(parsedTop.Nodes);
        var rawProxy = parsedTop.Nodes[0].RawProxy;
        Assert.NotNull(rawProxy);
        Assert.Equal(System.Text.Json.JsonValueKind.String, rawProxy!["password"].ValueKind);
        Assert.Equal("123456", rawProxy["password"].GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.String, rawProxy["auth-str"].ValueKind);

        // 3. Stalled HTTP body after ResponseHeadersRead times out cleanly instead of hanging forever
        using var stallListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        stallListener.Start();
        var stallPort = ((System.Net.IPEndPoint)stallListener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(5000);
        var stallTask = Task.Run(async () =>
        {
            using var client = await stallListener.AcceptTcpClientAsync(serverCts.Token);
            using var ns = client.GetStream();
            var reqBuf = new byte[1024];
            _ = await ns.ReadAsync(reqBuf, serverCts.Token);
            var headers = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 500\r\n\r\n");
            await ns.WriteAsync(headers, serverCts.Token);
            await ns.FlushAsync(serverCts.Token);
            try { await Task.Delay(5000, serverCts.Token); } catch { }
        });

        await Assert.ThrowsAsync<TimeoutException>(() =>
            Dart.Core.Parsers.SubscriptionService.ExecuteGetForTestAsync(
                new Uri($"http://127.0.0.1:{stallPort}/stalled"),
                "mihomo/1.18.10",
                proxyPort: 0,
                bodyReadTimeoutMs: 350,
                CancellationToken.None));
        serverCts.Cancel();
        try { await stallTask; } catch { }

        // 4. HTTP 200 HTML page for remote rule-set throws InvalidDataException (never overwrites with 0 rules)
        using var htmlListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        htmlListener.Start();
        var htmlPort = ((System.Net.IPEndPoint)htmlListener.LocalEndpoint).Port;
        var htmlTask = Task.Run(async () =>
        {
            using var client = await htmlListener.AcceptTcpClientAsync();
            using var ns = client.GetStream();
            var reqBuf = new byte[4096];
            var totalRead = 0;
            while (totalRead < reqBuf.Length)
            {
                var n = await ns.ReadAsync(reqBuf.AsMemory(totalRead));
                if (n <= 0) break;
                totalRead += n;
                if (System.Text.Encoding.ASCII.GetString(reqBuf, 0, totalRead).Contains("\r\n\r\n", StringComparison.Ordinal))
                    break;
            }
            var body = "<html><body>502 Bad Gateway</body></html>";
            var resp = System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
            await ns.WriteAsync(resp);
            await ns.FlushAsync();
            try { client.Client.Shutdown(System.Net.Sockets.SocketShutdown.Send); } catch { }
            try { while (await ns.ReadAsync(reqBuf) > 0) { } } catch { }
        });

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Dart.Core.Parsers.SubscriptionService.FetchRemoteRuleSetAsync($"http://127.0.0.1:{htmlPort}/rules.txt", "direct", proxyPort: 0));
        await htmlTask;
    }

    [Fact]
    public void BoostAudit_CrashLogLevelTunDiagnosticsHttp200AndUwpSystemFilter()
    {
        // 1. Core unexpected exit logs at "error" level
        Assert.Equal("error", CoreManager.DetectLogLevel("[gui] Fletch process exited unexpectedly (code -1)."));
        Assert.Equal("error", CoreManager.DetectLogLevel("[gui] Elevated core process exited unexpectedly (code 1)."));

        // 2. Proxy CONNECT 200 parser accepts RFC 9112 empty reason-phrase
        Assert.True(ToolboxService.IsHttp200StatusLine("HTTP/1.1 200"));
        Assert.True(ToolboxService.IsHttp200StatusLine("HTTP/1.1 200 Connection Established"));
        Assert.False(ToolboxService.IsHttp200StatusLine("HTTP/1.1 2000 Weird"));
        Assert.False(ToolboxService.IsHttp200StatusLine("HTTP/1.1 502 Bad Gateway"));

        // 3. TUN Fake-IP (198.18.0.0/15) on system DNS is not flagged as divergent/poisoned
        var (status, code, values) = ToolboxService.AssessDnsAnomalies([
            new DnsProbeItem { Id = "system", Status = "pass", Answers = ["198.18.0.5"] },
            new DnsProbeItem { Id = "local", Status = "pass", Answers = ["142.250.190.46"] },
            new DnsProbeItem { Id = "remote", Status = "pass", Answers = ["142.250.190.46"] }
        ]);
        Assert.Equal("pass", status);
        Assert.Equal("no-anomaly", code);
        Assert.Empty(values);

        // 4. UWP system filter hides Chrome Sandbox, CapturePicker, and raw GUIDs while keeping user apps
        Assert.True(UwpLoopbackService.IsSystemAppContainer("Chrome Sandbox", "cr.sb.ncr12345"));
        Assert.True(UwpLoopbackService.IsSystemAppContainer("1527c705-839a-4832-9118-54d4Bd6a0c89", ""));
        Assert.True(UwpLoopbackService.IsSystemAppContainer("CapturePicker", ""));
        Assert.False(UwpLoopbackService.IsSystemAppContainer("ChatGPT", "OpenAI.ChatGPT-Desktop_2p2nqsd0c76g0"));
    }

    [Fact]
    public void LegacyMihomoNamingCompat_DeserializesAndMigratesSeamlessly()
    {
        // 1. ProxyNode reads legacy "mihomoProxy" into RawProxy and re-serializes cleanly as "rawProxy" only
        var legacyNodeJson = """{"name":"HK-Legacy","type":"ss","server":"1.2.3.4","port":8388,"mihomoProxy":{"name":"HK-Legacy","type":"ss","cipher":"aes-256-gcm"}}""";
        var node = System.Text.Json.JsonSerializer.Deserialize(legacyNodeJson, Dart.Core.Serialization.DartJsonContext.Default.ProxyNode);
        Assert.NotNull(node);
        Assert.NotNull(node!.RawProxy);
        Assert.Equal("aes-256-gcm", node.RawProxy!["cipher"].GetString());
        var reserializedNode = System.Text.Json.JsonSerializer.Serialize(node, Dart.Core.Serialization.DartJsonContext.Default.ProxyNode);
        Assert.Contains("\"rawProxy\"", reserializedNode);
        Assert.DoesNotContain("\"mihomoProxy\"", reserializedNode);

        // 2. AppStoreIndex reads legacy "geoUpdatedAt_mihomo"/"geoAttemptedAt_mihomo" and re-serializes cleanly
        var legacyIndexJson = """{"geoUpdatedAt_mihomo":1700000100000,"geoAttemptedAt_mihomo":1700000200000}""";
        var index = System.Text.Json.JsonSerializer.Deserialize(legacyIndexJson, Dart.Core.Serialization.DartJsonContext.Default.AppStoreIndex);
        Assert.NotNull(index);
        Assert.Equal(1700000100000L, index!.GeoUpdatedAt);
        Assert.Equal(1700000200000L, index.GeoAttemptedAt);
        var reserializedIndex = System.Text.Json.JsonSerializer.Serialize(index, Dart.Core.Serialization.DartJsonContext.Default.AppStoreIndex);
        Assert.Contains("\"geoUpdatedAt\"", reserializedIndex);
        Assert.Contains("\"geoAttemptedAt\"", reserializedIndex);
        Assert.DoesNotContain("geoUpdatedAt_mihomo", reserializedIndex);
        Assert.DoesNotContain("geoAttemptedAt_mihomo", reserializedIndex);

        // 3. SmartSelectionEngine deserializes Fletch Smart v2 /proxies/{name}/smart JSON via AOT context without client-side state files
        var smartDir = Path.Combine(_tempDir, "smart-legacy-hash");
        Directory.CreateDirectory(smartDir);
        const string subId = "sub-compat-1";
        var inspectJson = """
            {
              "group": "🧠 Smart",
              "mode": "balanced",
              "preferred": "",
              "egressGeneration": 2,
              "members": [
                { "tag": "HK-01", "alive": true, "ewmaRttMs": 42.0, "jitterMs": 6.5, "throughputKbps": 95000, "failureRate": 0.0, "samples": 8, "cost": 0.2 }
              ],
              "buckets": [
                { "network": "tcp", "bucket": "example.com", "selected": "HK-01", "ttlRemainingMs": 480000 }
              ],
              "decisions": [
                { "sequence": 7, "timestamp": 1700000100, "group": "🧠 Smart", "bucket": "example.com", "rawHost": "example.com", "network": "tcp", "selected": "HK-01", "reason": "initial" }
              ]
            }
            """;
        var parsedInspect = System.Text.Json.JsonSerializer.Deserialize(inspectJson, Dart.Core.Serialization.DartJsonContext.Default.SmartInspectResponse);
        Assert.NotNull(parsedInspect);

        var engine = new SmartSelectionEngine();
        engine.ActivateContext(subId);
        engine.UpdateFromKernelInspect(parsedInspect);
        var qualities = engine.GetNodeQualities();
        Assert.True(qualities.ContainsKey("HK-01"));
        Assert.Equal("excellent", qualities["HK-01"].Level);
        Assert.True(qualities["HK-01"].Ewma > 0);
        Assert.Equal(95000, qualities["HK-01"].ThroughputKbps);
        Assert.False(File.Exists(Path.Combine(smartDir, "smart-model-state.json")));

        // 4. CoreManager .retired-core-cleanup-v2 deletes legacy runtime\mihomo\ and retired runtime\core\ Mihomo/MMDB artifacts
        var cleanupRoot = Path.Combine(_tempDir, "core-retired-cleanup");
        var legacyRuntimeMihomo = Path.Combine(cleanupRoot, "runtime", "mihomo");
        var runtimeCore = Path.Combine(cleanupRoot, "runtime", "core");
        Directory.CreateDirectory(legacyRuntimeMihomo);
        Directory.CreateDirectory(runtimeCore);
        File.WriteAllText(Path.Combine(legacyRuntimeMihomo, "mihomo.exe"), "old");
        File.WriteAllText(Path.Combine(runtimeCore, "mihomo.exe"), "old");
        File.WriteAllText(Path.Combine(runtimeCore, "country.mmdb"), "old");
        File.WriteAllText(Path.Combine(runtimeCore, "ASN.mmdb"), "old");
        File.WriteAllText(Path.Combine(runtimeCore, "geoip.dat"), "old");
        File.WriteAllText(Path.Combine(runtimeCore, "geosite.dat"), "old");
        File.WriteAllText(Path.Combine(runtimeCore, "geodata-meta.json"), """{"geoip":{"etag":"v1"}}""");
        File.WriteAllText(Path.Combine(runtimeCore, AppConstants.FletchGeoDataFileName), "keep-fgd");

        var cleanupStore = new AppStore(cleanupRoot);
        using var cleanedCore = new CoreManager(cleanupStore, bundledBinDirectory: Path.Combine(_tempDir, "empty-bundled"));
        Assert.Equal(runtimeCore, cleanedCore.CoreDataDirectory);
        Assert.True(File.Exists(Path.Combine(cleanupRoot, "runtime", ".retired-core-cleanup-v2")));
        Assert.False(Directory.Exists(legacyRuntimeMihomo));
        Assert.False(File.Exists(Path.Combine(runtimeCore, "mihomo.exe")));
        Assert.False(File.Exists(Path.Combine(runtimeCore, "country.mmdb")));
        Assert.False(File.Exists(Path.Combine(runtimeCore, "ASN.mmdb")));
        Assert.False(File.Exists(Path.Combine(runtimeCore, "geoip.dat")));
        Assert.False(File.Exists(Path.Combine(runtimeCore, "geosite.dat")));
        Assert.False(File.Exists(Path.Combine(runtimeCore, "geodata-meta.json")));
        Assert.True(File.Exists(Path.Combine(runtimeCore, AppConstants.FletchGeoDataFileName)));
    }

    [Fact]
    public void AppStore_RollsBackInMemoryStateWhenConfigWriteFails()
    {
        var dir = Path.Combine(_tempDir, "tx-rollback");
        Directory.CreateDirectory(dir);
        var store = new AppStore(dir);

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-1",
            Name = "Original Sub",
            Url = "https://example.com/sub1",
            Format = "links",
            AutoUpdateMinutes = 60,
            UpdateViaProxy = false,
            Nodes = [new ProxyNode { Name = "HK-01", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw1" }],
            Raw = "ss://orig-sub1"
        });
        store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "lr-1",
            Name = "Orig Rule",
            Mode = "structured",
            MatchType = "domain_suffix",
            Values = ["example.com"],
            Target = "direct",
            Enabled = true
        });
        store.SaveCustomNode(new CustomNodeRecord
        {
            Id = "cn-1",
            Enabled = true,
            Node = new ProxyNode { Name = "Custom-1", Type = "ss", Server = "1.2.3.4", Port = 8388, Cipher = "aes-128-gcm", Password = "pwc1" }
        });
        store.UpdateSettings(s => { s.Theme = "light"; s.MixedPort = 7891; });

        // Warm _cachedProfile before locking config.json
        var cachedBefore = store.GetSubscription("sub-1", includeRaw: false);
        Assert.NotNull(cachedBefore);
        Assert.Equal("Original Sub", cachedBefore!.Name);

        var origMutationVer = store.StoreMutationVersion;
        var origCustomVer = store.CustomNodesVersion;
        var origProfileFiles = Directory.GetFiles(store.ProfilesDirectory).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToArray();

        static void AssertLockedWriteFails(Action act)
        {
            var ex = Assert.ThrowsAny<Exception>(act);
            Assert.True(ex is IOException or UnauthorizedAccessException,
                $"Expected IOException or UnauthorizedAccessException, got {ex.GetType().Name}: {ex.Message}");
        }

        using (new FileStream(store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            AssertLockedWriteFails(() => store.RemoveSubscription("sub-1"));
            AssertLockedWriteFails(() => store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-1",
                Name = "Mutated Sub",
                Url = "https://example.com/mutated",
                Format = "links",
                Nodes = [new ProxyNode { Name = "JP-99", Type = "ss", Server = "2.2.2.2", Port = 8388, Cipher = "aes-128-gcm", Password = "pw2" }],
                Raw = "ss://mutated-sub1"
            }));
            AssertLockedWriteFails(() => store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-new",
                Name = "New Sub",
                Format = "links",
                Nodes = [new ProxyNode { Name = "US-01", Type = "ss", Server = "3.3.3.3", Port = 8388, Cipher = "aes-128-gcm", Password = "pw3" }],
                Raw = "ss://new-sub"
            }));
            AssertLockedWriteFails(() => store.UpdateSettings(s => { s.Theme = "dark"; s.MixedPort = 17890; }));
            AssertLockedWriteFails(() => store.UpdateSubscriptionMetadata("sub-1", e =>
            {
                e.Name = "Renamed While Locked";
                e.AutoUpdateMinutes = 720;
                e.UpdateViaProxy = true;
            }));
            AssertLockedWriteFails(() => store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "lr-2",
                Name = "Blocked Rule",
                Mode = "structured",
                MatchType = "domain_suffix",
                Values = ["blocked.test"],
                Target = "reject",
                Enabled = true
            }));
            AssertLockedWriteFails(() => store.RemoveLocalRule("lr-1"));
            AssertLockedWriteFails(() => store.SaveCustomNode(new CustomNodeRecord
            {
                Id = "cn-2",
                Enabled = true,
                Node = new ProxyNode { Name = "Custom-2", Type = "ss", Server = "4.4.4.4", Port = 8388, Cipher = "aes-128-gcm", Password = "pwc2" }
            }));
            AssertLockedWriteFails(() => store.RemoveCustomNode("cn-1"));

            // All in-memory state, caches, scalars, versions, and payload files must remain rolled back
            var subs = store.ListSubscriptions();
            Assert.Single(subs);
            Assert.Equal("sub-1", subs[0].Id);
            Assert.Equal("Original Sub", subs[0].Name);
            Assert.Equal("https://example.com/sub1", subs[0].Url);
            Assert.Equal(60, subs[0].AutoUpdateMinutes);
            Assert.False(subs[0].UpdateViaProxy);
            Assert.Equal("sub-1", store.ActiveSubId);

            var hydratedCached = store.GetSubscription("sub-1", includeRaw: false);
            Assert.NotNull(hydratedCached);
            Assert.Equal("Original Sub", hydratedCached!.Name);
            Assert.Equal("HK-01", hydratedCached.Nodes[0].Name);

            var hydratedRaw = store.GetSubscription("sub-1", includeRaw: true);
            Assert.NotNull(hydratedRaw);
            Assert.Equal("Original Sub", hydratedRaw!.Name);
            Assert.Single(hydratedRaw.Nodes);
            Assert.Equal("HK-01", hydratedRaw.Nodes[0].Name);
            Assert.Equal("ss://orig-sub1", hydratedRaw.Raw);

            var settings = store.GetSettings();
            Assert.Equal("light", settings.Theme);
            Assert.Equal(7891, settings.MixedPort);
            Assert.Equal("light", store.CurrentTheme);
            Assert.Equal(7891, store.CurrentMixedPort);

            var rules = store.ListLocalRules();
            Assert.Single(rules);
            Assert.Equal("lr-1", rules[0].Id);

            var customNodes = store.ListCustomNodes();
            Assert.Single(customNodes);
            Assert.Equal("cn-1", customNodes[0].Id);

            Assert.Equal(origMutationVer, store.StoreMutationVersion);
            Assert.Equal(origCustomVer, store.CustomNodesVersion);

            var curProfileFiles = Directory.GetFiles(store.ProfilesDirectory).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToArray();
            Assert.Equal(origProfileFiles, curProfileFiles);
        }

        // After releasing lock, an unrelated write must persist original subscription (not corrupt disk with failed delete)
        store.UpdateSettings(s => s.Theme = "dark");
        Assert.Equal(origMutationVer + 1, store.StoreMutationVersion);

        var reloaded = new AppStore(dir);
        var reloadedSubs = reloaded.ListSubscriptions();
        Assert.Single(reloadedSubs);
        Assert.Equal("sub-1", reloadedSubs[0].Id);
        Assert.Equal("Original Sub", reloadedSubs[0].Name);
        Assert.Equal("sub-1", reloaded.ActiveSubId);
        Assert.Equal("dark", reloaded.GetSettings().Theme);
        var reloadedHydrated = reloaded.GetSubscription("sub-1", includeRaw: true);
        Assert.NotNull(reloadedHydrated);
        Assert.Equal("HK-01", reloadedHydrated!.Nodes[0].Name);
        Assert.Equal("ss://orig-sub1", reloadedHydrated.Raw);
        Assert.Single(reloaded.ListLocalRules());
        Assert.Single(reloaded.ListCustomNodes());
    }

    [Fact]
    public void AppStore_TryCommitRefreshApis_PreventResurrectionAndPreserveLiveEdits()
    {
        var dir = Path.Combine(_tempDir, "try-commit-refresh");
        Directory.CreateDirectory(dir);
        var store = new AppStore(dir);

        var initial = store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-live",
            Name = "Initial Name",
            Url = "https://example.com/old",
            Format = "links",
            AutoUpdateMinutes = 60,
            UpdateViaProxy = false,
            FallbackNodes = [new FallbackNodeEntry { Name = "HK-01", Fingerprint = "fp1" }],
            Nodes = [new ProxyNode { Name = "HK-01", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw1" }],
            Raw = "ss://v1"
        });
        Assert.True(initial.ObjectGeneration >= 1);
        Assert.Equal(1, initial.MetadataRevision);
        Assert.Equal(1, initial.SourceRevision);
        Assert.Equal(1, initial.ContentRevision);

        // 1. Ticketed refresh merges concurrent non-URL metadata edits while advancing ContentRevision
        Assert.True(store.TryBeginSubscriptionRefresh("sub-live", 1001, out var ticket1));
        Assert.True(store.TryBeginSubscriptionRefresh("sub-live", 1001, out var concurrentTicket));
        Assert.False(store.TryBeginSubscriptionRefresh("missing-sub", 1001, out _));

        Assert.True(store.TryUpdateSubscriptionMetadata("sub-live", e =>
        {
            e.Name = "Edited Name";
            e.AutoUpdateMinutes = 180;
            e.UpdateViaProxy = true;
        }));
        store.SetSubscriptionFallbackNodes("sub-live", [
            new FallbackNodeEntry { Name = "HK-01", Fingerprint = "fp1" },
            new FallbackNodeEntry { Name = "SG-01", Fingerprint = "fp2" }
        ]);
        Assert.False(store.TryUpdateSubscriptionMetadata("missing-sub", e => e.Name = "Nope"));

        var parsedV2 = new Dart.Core.Parsers.ParsedSubscriptionResult
        {
            Format = "links",
            Nodes = [new ProxyNode { Name = "JP-02", Type = "ss", Server = "2.2.2.2", Port = 8388, Cipher = "aes-128-gcm", Password = "pw2" }]
        };
        var ok = store.TryCommitSubscriptionRefresh(
            in ticket1, parsedV2, "ss://v2", new SubscriptionUserInfo { Total = 1000, Download = 250 },
            updatedAt: 1002, out var status1, out var prev1, out var saved1);
        Assert.True(ok);
        Assert.Equal(RefreshCommitStatus.Committed, status1);
        Assert.NotNull(prev1);
        Assert.NotNull(saved1);
        Assert.Equal("ss://v1", prev1!.Raw);
        Assert.Equal("HK-01", prev1.Nodes[0].Name);
        Assert.Equal("Edited Name", saved1!.Name);
        Assert.Equal("https://example.com/old", saved1.Url);
        Assert.Equal(180, saved1.AutoUpdateMinutes);
        Assert.True(saved1.UpdateViaProxy);
        Assert.Equal("JP-02", saved1.Nodes[0].Name);
        Assert.Equal("ss://v2", saved1.Raw);
        Assert.Equal(1000, saved1.UserInfo?.Total);
        Assert.Equal(2, saved1.FallbackNodes!.Count);
        Assert.Equal(ticket1.ContentRevision + 1, saved1.ContentRevision);

        // 2. Newer ContentRevision strictly rejects out-of-order concurrent refresh (ContentSuperseded)
        var parsedStale = new Dart.Core.Parsers.ParsedSubscriptionResult
        {
            Format = "links",
            Nodes = [new ProxyNode { Name = "STALE-99", Type = "ss", Server = "9.9.9.9", Port = 8388, Cipher = "aes-128-gcm", Password = "pw9" }]
        };
        Assert.False(store.TryCommitSubscriptionRefresh(
            in concurrentTicket, parsedStale, "ss://stale", null, 1003, out var supersededStatus, out var supPrev, out var supSaved));
        Assert.Equal(RefreshCommitStatus.ContentSuperseded, supersededStatus);
        Assert.Null(supPrev);
        Assert.Null(supSaved);
        Assert.Equal("JP-02", store.GetSubscription("sub-live")!.Nodes[0].Name);

        // 3. URL change strictly rejects in-flight refresh from old URL (SourceChanged - D03)
        Assert.True(store.TryBeginSubscriptionRefresh("sub-live", 1100, out var ticketOldUrl));
        Assert.True(store.TryUpdateSubscriptionMetadata("sub-live", e => e.Url = "https://example.com/new"));
        Assert.Equal(ticketOldUrl.SourceRevision + 1, store.GetSubscriptionMetadata("sub-live")!.SourceRevision);
        Assert.False(store.TryCommitSubscriptionRefresh(
            in ticketOldUrl, parsedStale, "ss://old-url-nodes", null, 1101, out var srcStatus, out _, out _));
        Assert.Equal(RefreshCommitStatus.SourceChanged, srcStatus);
        // Even reverting URL string back still has higher SourceRevision and must stay rejected
        Assert.True(store.TryUpdateSubscriptionMetadata("sub-live", e => e.Url = "https://example.com/old"));
        Assert.False(store.TryCommitSubscriptionRefresh(
            in ticketOldUrl, parsedStale, "ss://old-url-nodes", null, 1102, out var srcStatus2, out _, out _));
        Assert.Equal(RefreshCommitStatus.SourceChanged, srcStatus2);
        Assert.Equal("JP-02", store.GetSubscription("sub-live")!.Nodes[0].Name);

        // 4. Conditional rollback rejects stale ObjectGeneration or stale ContentRevision and succeeds on exact match
        Assert.False(store.TryRollbackSubscriptionContent("sub-live", saved1.ObjectGeneration + 99, saved1.ContentRevision, prev1, out _));
        Assert.False(store.TryRollbackSubscriptionContent("sub-live", saved1.ObjectGeneration, saved1.ContentRevision - 1, prev1, out _));
        Assert.True(store.TryRollbackSubscriptionContent("sub-live", saved1.ObjectGeneration, saved1.ContentRevision, prev1, out var rolledBack));
        Assert.NotNull(rolledBack);
        Assert.Equal("HK-01", rolledBack!.Nodes[0].Name);
        Assert.Equal("ss://v1", rolledBack.Raw);
        Assert.Equal("Edited Name", rolledBack.Name);
        Assert.Equal(saved1.ContentRevision + 1, rolledBack.ContentRevision);
        Assert.False(store.TryRollbackSubscriptionContent("sub-live", saved1.ObjectGeneration, saved1.ContentRevision, prev1, out _));

        // 5. Delete -> Deleted; Same-ID recreate -> Replaced; stale rollback -> rejected
        Assert.True(store.TryBeginSubscriptionRefresh("sub-live", 1200, out var ticketBeforeDel));
        Assert.True(store.RemoveSubscription("sub-live"));
        Assert.False(store.TryCommitSubscriptionRefresh(
            in ticketBeforeDel, parsedV2, "ss://v3", null, 1201, out var delStatus, out var delPrev, out var delSaved));
        Assert.Equal(RefreshCommitStatus.Deleted, delStatus);
        Assert.Null(delPrev);
        Assert.Null(delSaved);
        Assert.Empty(store.ListSubscriptions());

        var recreated = store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-live",
            Name = "Recreated Sub",
            Url = "https://example.com/old",
            Format = "links",
            Nodes = [new ProxyNode { Name = "NEW-01", Type = "ss", Server = "3.3.3.3", Port = 8388, Cipher = "aes-128-gcm", Password = "pw3" }],
            Raw = "ss://recreated"
        });
        Assert.True(recreated.ObjectGeneration > ticketBeforeDel.ObjectGeneration);
        Assert.False(store.TryCommitSubscriptionRefresh(
            in ticketBeforeDel, parsedStale, "ss://ghost", null, 1203, out var repStatus, out _, out _));
        Assert.Equal(RefreshCommitStatus.Replaced, repStatus);
        Assert.False(store.TryRollbackSubscriptionContent(
            "sub-live", ticketBeforeDel.ObjectGeneration, recreated.ContentRevision, prev1, out _));
        Assert.Equal("NEW-01", store.GetSubscription("sub-live")!.Nodes[0].Name);

        // 6. ReplaceSnapshot increments StoreEpoch and rejects in-flight refresh ticket (Replaced)
        Assert.True(store.TryBeginSubscriptionRefresh("sub-live", 1300, out var ticketBeforeSnap));
        var epochBefore = store.StoreEpoch;
        store.ReplaceSnapshot(store.ExportSnapshot());
        Assert.Equal(epochBefore + 1, store.StoreEpoch);
        Assert.False(store.TryCommitSubscriptionRefresh(
            in ticketBeforeSnap, parsedStale, "ss://pre-snap", null, 1301, out var snapStatus, out _, out _));
        Assert.Equal(RefreshCommitStatus.Replaced, snapStatus);

        // 7. Custom rule-set ticketed refresh, Target/Url SourceChanged, ContentSuperseded, Replaced, Deleted, and error rejection
        var crsInit = store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-live",
            Name = "Rule A",
            Url = "https://example.com/r.txt",
            Target = "direct",
            Enabled = true,
            AutoUpdateMinutes = 120,
            Rules = ["DOMAIN-SUFFIX,a.com,DIRECT"]
        });
        Assert.True(store.TryBeginCustomRuleSetRefresh("crs-live", 3001, out var crsTicket1));
        Assert.True(store.TryBeginCustomRuleSetRefresh("crs-live", 3001, out var crsTicketConcurrent));
        var crsLiveEdit = store.GetCustomRuleSet("crs-live")!;
        crsLiveEdit.Name = "Rule A Edited";
        crsLiveEdit.AutoUpdateMinutes = 240;
        store.SaveCustomRuleSet(crsLiveEdit);

        Assert.True(store.TryCommitCustomRuleSetRefresh(
            in crsTicket1, null, "network timeout", 3002, out var crsErrStatus, out _, out var crsAfterErr));
        Assert.Equal(RefreshCommitStatus.Committed, crsErrStatus);
        Assert.Equal("network timeout", crsAfterErr!.Error);
        Assert.Single(crsAfterErr.Rules);

        Assert.True(store.TryCommitCustomRuleSetRefresh(
            in crsTicket1, ["DOMAIN-SUFFIX,b.com,DIRECT", "DOMAIN-SUFFIX,c.com,DIRECT"], null, 4002,
            out var crsOkStatus, out var crsPrev, out var crsSaved));
        Assert.Equal(RefreshCommitStatus.Committed, crsOkStatus);
        Assert.Null(crsSaved!.Error);
        Assert.Equal("Rule A Edited", crsSaved.Name);
        Assert.Equal(240, crsSaved.AutoUpdateMinutes);
        Assert.Equal(2, crsSaved.Rules.Count);
        Assert.Single(crsPrev!.Rules);
        Assert.Equal(crsInit.ContentRevision + 1, crsSaved.ContentRevision);

        // Stale concurrent rule-set commit (both rules AND error) rejected as ContentSuperseded
        Assert.False(store.TryCommitCustomRuleSetRefresh(
            in crsTicketConcurrent, ["DOMAIN-SUFFIX,stale.com,DIRECT"], null, 4003, out var crsSupRules, out _, out _));
        Assert.Equal(RefreshCommitStatus.ContentSuperseded, crsSupRules);
        Assert.False(store.TryCommitCustomRuleSetRefresh(
            in crsTicketConcurrent, null, "late error", 4004, out var crsSupErr, out _, out _));
        Assert.Equal(RefreshCommitStatus.ContentSuperseded, crsSupErr);
        Assert.Null(store.GetCustomRuleSet("crs-live")!.Error);

        // Target change increments SourceRevision and rejects both rules and error commits (SourceChanged)
        Assert.True(store.TryBeginCustomRuleSetRefresh("crs-live", 4100, out var crsTicketTarget));
        var crsTargetEdit = store.GetCustomRuleSet("crs-live")!;
        crsTargetEdit.Target = "proxy";
        store.SaveCustomRuleSet(crsTargetEdit);
        Assert.False(store.TryCommitCustomRuleSetRefresh(
            in crsTicketTarget, ["DOMAIN-SUFFIX,wrong-target.com,DIRECT"], null, 4101, out var crsTgtSt, out _, out _));
        Assert.Equal(RefreshCommitStatus.SourceChanged, crsTgtSt);
        Assert.False(store.TryCommitCustomRuleSetRefresh(
            in crsTicketTarget, null, "stale target error", 4102, out var crsTgtErrSt, out _, out _));
        Assert.Equal(RefreshCommitStatus.SourceChanged, crsTgtErrSt);

        // Url change also increments SourceRevision and rejects stale commits (SourceChanged)
        Assert.True(store.TryBeginCustomRuleSetRefresh("crs-live", 4200, out var crsTicketUrl));
        var crsUrlEdit = store.GetCustomRuleSet("crs-live")!;
        crsUrlEdit.Url = "https://example.com/r2.txt";
        store.SaveCustomRuleSet(crsUrlEdit);
        Assert.False(store.TryCommitCustomRuleSetRefresh(
            in crsTicketUrl, ["DOMAIN-SUFFIX,wrong-url.com,PROXY"], null, 4201, out var crsUrlSt, out _, out _));
        Assert.Equal(RefreshCommitStatus.SourceChanged, crsUrlSt);

        // Conditional rule-set rollback
        Assert.False(store.TryRollbackCustomRuleSetContent("crs-live", crsSaved.ObjectGeneration + 1, crsSaved.ContentRevision, crsPrev, out _));
        Assert.False(store.TryRollbackCustomRuleSetContent("crs-live", crsSaved.ObjectGeneration, crsSaved.ContentRevision - 1, crsPrev, out _));
        Assert.True(store.TryRollbackCustomRuleSetContent("crs-live", crsSaved.ObjectGeneration, crsSaved.ContentRevision, crsPrev, out var crsRolled));
        Assert.NotNull(crsRolled);
        Assert.Single(crsRolled!.Rules);
        Assert.Equal("proxy", crsRolled.Target);
        Assert.Equal("https://example.com/r2.txt", crsRolled.Url);
        Assert.False(store.TryRollbackCustomRuleSetContent("crs-live", crsSaved.ObjectGeneration, crsSaved.ContentRevision, crsPrev, out _));

        // Delete -> Deleted, recreate -> Replaced, ReplaceSnapshot -> Replaced
        Assert.True(store.TryBeginCustomRuleSetRefresh("crs-live", 4300, out var crsTicketDel));
        Assert.True(store.RemoveCustomRuleSet("crs-live"));
        Assert.False(store.TryCommitCustomRuleSetRefresh(
            in crsTicketDel, ["DOMAIN-SUFFIX,z.com,DIRECT"], null, 4301, out var crsDelSt, out _, out _));
        Assert.Equal(RefreshCommitStatus.Deleted, crsDelSt);
        Assert.False(store.TryCommitCustomRuleSetRefresh(
            in crsTicketDel, null, "deleted err", 4302, out var crsDelErrSt, out _, out _));
        Assert.Equal(RefreshCommitStatus.Deleted, crsDelErrSt);
        Assert.Empty(store.ListCustomRuleSets());

        var crsRecreated = store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-live",
            Name = "Recreated Rule",
            Url = "https://example.com/r2.txt",
            Target = "proxy",
            Enabled = true,
            Rules = ["DOMAIN-SUFFIX,fresh.com,PROXY"]
        });
        Assert.True(crsRecreated.ObjectGeneration > crsTicketDel.ObjectGeneration);
        Assert.False(store.TryCommitCustomRuleSetRefresh(
            in crsTicketDel, ["DOMAIN-SUFFIX,ghost.com,PROXY"], null, 4303, out var crsRepSt, out _, out _));
        Assert.Equal(RefreshCommitStatus.Replaced, crsRepSt);
        Assert.False(store.TryCommitCustomRuleSetRefresh(
            in crsTicketDel, null, "ghost err", 4304, out var crsRepErrSt, out _, out _));
        Assert.Equal(RefreshCommitStatus.Replaced, crsRepErrSt);

        Assert.True(store.TryBeginCustomRuleSetRefresh("crs-live", 4400, out var crsTicketSnap));
        store.ReplaceSnapshot(store.ExportSnapshot());
        Assert.False(store.TryCommitCustomRuleSetRefresh(
            in crsTicketSnap, ["DOMAIN-SUFFIX,pre-snap.com,PROXY"], null, 4401, out var crsSnapSt, out _, out _));
        Assert.Equal(RefreshCommitStatus.Replaced, crsSnapSt);
    }

    [Fact]
    public void AppStore_TryRestoreSubscriptionContent_PreservesLiveMetadataHandlesUserInfoAndRollsBackOnLock()
    {
        var dir = Path.Combine(_tempDir, "try-restore-content");
        Directory.CreateDirectory(dir);
        var store = new AppStore(dir);

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-restore",
            Name = "Live Name",
            Url = "https://example.com/live",
            Format = "links",
            AutoUpdateMinutes = 120,
            UpdateViaProxy = true,
            AutoUpdateLastAttemptAt = 9999,
            UserInfo = new SubscriptionUserInfo { Total = 5000, Download = 500 },
            FallbackNodes = [new FallbackNodeEntry { Name = "Live-FB", Fingerprint = "fp-live" }],
            Nodes = [new ProxyNode { Name = "Live-Node", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw1" }],
            Raw = "ss://live-raw",
            UpdatedAt = 5000
        });

        // 1. replaceUserInfo: false preserves live metadata AND live UserInfo while swapping payload/raw
        var editedContent = new HydratedSubscription
        {
            Id = "sub-restore",
            Name = "Stale Snapshot Name",
            Url = "https://example.com/stale",
            AutoUpdateMinutes = 15,
            UpdateViaProxy = false,
            AutoUpdateLastAttemptAt = 1,
            UserInfo = new SubscriptionUserInfo { Total = 1, Download = 1 },
            FallbackNodes = [new FallbackNodeEntry { Name = "Stale-FB", Fingerprint = "fp-stale" }],
            Format = "links",
            Nodes = [new ProxyNode { Name = "Edited-Node", Type = "ss", Server = "2.2.2.2", Port = 8388, Cipher = "aes-128-gcm", Password = "pw2" }],
            Raw = "ss://edited-raw",
            UpdatedAt = 6000
        };
        Assert.True(store.TryRestoreSubscriptionContent(
            "sub-restore", editedContent, out var prev1, out var saved1, replaceUserInfo: false));
        Assert.NotNull(prev1);
        Assert.NotNull(saved1);
        Assert.Equal("Live-Node", prev1!.Nodes[0].Name);
        Assert.Equal("ss://live-raw", prev1.Raw);
        Assert.Equal("Live Name", saved1!.Name);
        Assert.Equal("https://example.com/live", saved1.Url);
        Assert.Equal(120, saved1.AutoUpdateMinutes);
        Assert.True(saved1.UpdateViaProxy);
        Assert.Equal(9999, saved1.AutoUpdateLastAttemptAt);
        Assert.Equal("Live-FB", Assert.Single(saved1.FallbackNodes!).Name);
        Assert.Equal(5000, saved1.UserInfo?.Total);
        Assert.Equal("Edited-Node", saved1.Nodes[0].Name);
        Assert.Equal("ss://edited-raw", saved1.Raw);
        Assert.Equal(6000, saved1.UpdatedAt);

        // 2. replaceUserInfo: true (default) replaces UserInfo while still preserving live metadata
        var historySnap = new HydratedSubscription
        {
            Id = "sub-restore",
            Name = "Old History Name",
            Url = "https://example.com/old",
            AutoUpdateMinutes = 30,
            UpdateViaProxy = false,
            UserInfo = new SubscriptionUserInfo { Total = 8888, Download = 88 },
            Format = "links",
            Nodes = [new ProxyNode { Name = "History-Node", Type = "ss", Server = "3.3.3.3", Port = 8388, Cipher = "aes-128-gcm", Password = "pw3" }],
            Raw = "ss://history-raw",
            UpdatedAt = 4000
        };
        Assert.True(store.TryRestoreSubscriptionContent("sub-restore", historySnap, out var prev2, out var saved2));
        Assert.Equal("Edited-Node", prev2!.Nodes[0].Name);
        Assert.Equal("Live Name", saved2!.Name);
        Assert.Equal("https://example.com/live", saved2.Url);
        Assert.Equal(120, saved2.AutoUpdateMinutes);
        Assert.True(saved2.UpdateViaProxy);
        Assert.Equal(9999, saved2.AutoUpdateLastAttemptAt);
        Assert.Equal("Live-FB", Assert.Single(saved2.FallbackNodes!).Name);
        Assert.Equal(8888, saved2.UserInfo?.Total);
        Assert.Equal("History-Node", saved2.Nodes[0].Name);
        Assert.Equal("ss://history-raw", saved2.Raw);
        Assert.Equal(4000, saved2.UpdatedAt);

        // 3. Rollback on locked config.json leaves state, mutation version, and staged files clean
        var verBeforeLock = store.StoreMutationVersion;
        var filesBeforeLock = Directory.GetFiles(store.ProfilesDirectory).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        using (new FileStream(store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var ex = Assert.ThrowsAny<Exception>(() => store.TryRestoreSubscriptionContent(
                "sub-restore", editedContent, out _, out _));
            Assert.True(ex is IOException or UnauthorizedAccessException);
            Assert.Equal(verBeforeLock, store.StoreMutationVersion);
            var cur = store.GetSubscription("sub-restore", includeRaw: true);
            Assert.NotNull(cur);
            Assert.Equal("History-Node", cur!.Nodes[0].Name);
            Assert.Equal("ss://history-raw", cur.Raw);
            var filesDuringLock = Directory.GetFiles(store.ProfilesDirectory).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToArray();
            Assert.Equal(filesBeforeLock, filesDuringLock);
        }

        // 4. Deleted ID returns false without resurrecting
        Assert.True(store.RemoveSubscription("sub-restore"));
        Assert.False(store.TryRestoreSubscriptionContent("sub-restore", historySnap, out var delPrev, out var delSaved));
        Assert.Null(delPrev);
        Assert.Null(delSaved);
        Assert.Empty(store.ListSubscriptions());
    }

    [Fact]
    public void BackupService_EnforcesSymmetrical64MbLimitOnExportWithoutCorruptingDestination()
    {
        var dir = Path.Combine(_tempDir, "backup-64mb-limit");
        Directory.CreateDirectory(dir);
        var store = new AppStore(dir);
        var history = new ProfileHistoryStore(dir);
        var backups = new BackupService(store, history);

        // Normal < 64 MB backup exports and restores cleanly
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "normal-sub",
            Name = "Normal Profile",
            Format = "links",
            Nodes = [new ProxyNode { Name = "HK-01", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }],
            Raw = "ss://normal-content"
        });
        var normalDest = Path.Combine(dir, "normal-backup.json");
        backups.ExportBackup(normalDest);
        Assert.True(File.Exists(normalDest));
        var normalBackupText = File.ReadAllText(normalDest);

        store.RemoveSubscription("normal-sub");
        Assert.Empty(store.ListSubscriptions());
        var summary = backups.SelectBackupFile(normalDest);
        Assert.Equal(1, summary.Configs);
        backups.RestoreSelectedBackup(summary.Token);
        Assert.Single(store.ListSubscriptions());
        Assert.Equal("normal-sub", store.ListSubscriptions()[0].Id);

        // Seed > 64 MB total raw content across two subscriptions (2 x 33 MB = 66 MB)
        var raw33Mb = new string('A', 33 * 1024 * 1024);
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "big-1",
            Name = "Big One",
            Format = "links",
            Nodes = [new ProxyNode { Name = "N1", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw1" }],
            Raw = raw33Mb
        });
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "big-2",
            Name = "Big Two",
            Format = "links",
            Nodes = [new ProxyNode { Name = "N2", Type = "ss", Server = "1.1.1.2", Port = 8388, Cipher = "aes-128-gcm", Password = "pw2" }],
            Raw = raw33Mb
        });

        var oversizedDest = Path.Combine(dir, "oversized-backup.json");
        var ex = Assert.Throws<InvalidDataException>(() => backups.ExportBackup(oversizedDest));
        Assert.Contains("64 MB", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(oversizedDest));
        Assert.Empty(Directory.GetFiles(dir, "oversized-backup.json.tmp-*"));

        // Overwriting an existing valid backup file with an oversized export must leave the existing file intact
        var exOverwrite = Assert.Throws<InvalidDataException>(() => backups.ExportBackup(normalDest));
        Assert.Contains("64 MB", exOverwrite.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(normalBackupText, File.ReadAllText(normalDest));
    }

    [Fact]
    public void AppStore_BackupIndexDegraded_PreservesBackupPayloadsAndHealsOnUnlock()
    {
        var dir = Path.Combine(_tempDir, "bak-degraded");
        Directory.CreateDirectory(dir);
        var store = new AppStore(dir);

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-bak",
            Name = "Sub V1",
            Format = "links",
            Nodes = [new ProxyNode { Name = "HK-V1", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw1" }],
            Raw = "ss://v1-payload"
        });
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-bak",
            Name = "Rules V1",
            Target = "direct",
            Rules = ["DOMAIN-SUFFIX,v1.example.com,DIRECT"]
        });
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-recreate",
            Name = "Recreate V1",
            Format = "links",
            Nodes = [new ProxyNode { Name = "SG-V1", Type = "ss", Server = "3.3.3.3", Port = 8388, Cipher = "aes-128-gcm", Password = "pw3" }],
            Raw = "ss://recreate-v1"
        });
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-recreate",
            Name = "Recreate Rules V1",
            Target = "direct",
            Rules = ["DOMAIN-SUFFIX,recreate-v1.example.com,DIRECT"]
        });
        Assert.False(store.IsBackupDegraded);

        var v1ProfileFiles = Directory.GetFiles(store.ProfilesDirectory).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        var v1RuleFiles = Directory.GetFiles(store.RemoteRulesDirectory).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.Equal(4, v1ProfileFiles.Length);
        Assert.Equal(2, v1RuleFiles.Length);
        var v1FileDigests = v1ProfileFiles.Concat(v1RuleFiles).ToDictionary(static p => p, FileUtils.Sha256File, StringComparer.OrdinalIgnoreCase);

        // Lock config.json.bak exclusively so backup index writes fail while primary commits succeed
        using (new FileStream(store.ConfigBackupPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-bak",
                Name = "Sub V2",
                Format = "links",
                Nodes = [new ProxyNode { Name = "JP-V2", Type = "ss", Server = "2.2.2.2", Port = 8388, Cipher = "aes-128-gcm", Password = "pw2" }],
                Raw = "ss://v2-payload"
            });
            Assert.True(store.IsBackupDegraded);

            store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "crs-bak",
                Name = "Rules V2",
                Target = "direct",
                Rules = ["DOMAIN-SUFFIX,v2.example.com,DIRECT"]
            });
            Assert.True(store.IsBackupDegraded);

            // Delete + same-ID recreate while .bak is locked must NOT overwrite protected unhashed V1 payload files in place
            Assert.True(store.RemoveSubscription("sub-recreate"));
            store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-recreate",
                Name = "Recreate V2",
                Format = "links",
                Nodes = [new ProxyNode { Name = "US-V2", Type = "ss", Server = "4.4.4.4", Port = 8388, Cipher = "aes-128-gcm", Password = "pw4" }],
                Raw = "ss://recreate-v2"
            });
            Assert.True(store.RemoveCustomRuleSet("crs-recreate"));
            store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "crs-recreate",
                Name = "Recreate Rules V2",
                Target = "direct",
                Rules = ["DOMAIN-SUFFIX,recreate-v2.example.com,DIRECT"]
            });

            // Old payloads still referenced by config.json.bak MUST survive and keep exact V1 content
            store.PruneOrphanPayloads();
            foreach (var (path, digest) in v1FileDigests)
            {
                Assert.True(File.Exists(path), $"Expected backup-referenced payload to survive: {path}");
                Assert.Equal(digest, FileUtils.Sha256File(path));
            }
        }

        // Verify cold reload still initializes _backupReferencedFiles from config.json.bak and preserves them across PruneOrphanPayloads
        var reopenedBeforeHeal = new AppStore(dir);
        reopenedBeforeHeal.PruneOrphanPayloads();
        foreach (var (path, digest) in v1FileDigests)
        {
            Assert.True(File.Exists(path));
            Assert.Equal(digest, FileUtils.Sha256File(path));
        }

        // Copy directory, corrupt primary config.json, and verify full recovery from config.json.bak + preserved v1 payloads
        var recDir = Path.Combine(_tempDir, "bak-degraded-recover");
        CopyDir(dir, recDir);
        File.WriteAllText(Path.Combine(recDir, "config.json"), "{corrupt-primary!!!");
        var recovered = new AppStore(recDir);
        var recSub = recovered.GetSubscription("sub-bak", includeRaw: true);
        Assert.NotNull(recSub);
        Assert.Equal("HK-V1", recSub!.Nodes[0].Name);
        Assert.Equal("ss://v1-payload", recSub.Raw);
        var recCrs = recovered.GetCustomRuleSet("crs-bak");
        Assert.NotNull(recCrs);
        Assert.Equal("DOMAIN-SUFFIX,v1.example.com,DIRECT", Assert.Single(recCrs!.Rules));
        var recRecreateSub = recovered.GetSubscription("sub-recreate", includeRaw: true);
        Assert.NotNull(recRecreateSub);
        Assert.Equal("SG-V1", recRecreateSub!.Nodes[0].Name);
        Assert.Equal("ss://recreate-v1", recRecreateSub.Raw);
        var recRecreateCrs = recovered.GetCustomRuleSet("crs-recreate");
        Assert.NotNull(recRecreateCrs);
        Assert.Equal("DOMAIN-SUFFIX,recreate-v1.example.com,DIRECT", Assert.Single(recRecreateCrs!.Rules));

        // Once config.json.bak is unlocked, next commit heals IsBackupDegraded and allows pruning old v1 payloads
        store.UpdateSettings(s => s.Theme = "dark");
        Assert.False(store.IsBackupDegraded);
        store.PruneOrphanPayloads();
        foreach (var f in v1ProfileFiles) Assert.False(File.Exists(f));
        foreach (var f in v1RuleFiles) Assert.False(File.Exists(f));
        var liveSub = store.GetSubscription("sub-bak", includeRaw: true);
        Assert.Equal("JP-V2", liveSub!.Nodes[0].Name);
        Assert.Equal("ss://v2-payload", liveSub.Raw);
        var liveRecreateSub = store.GetSubscription("sub-recreate", includeRaw: true);
        Assert.Equal("US-V2", liveRecreateSub!.Nodes[0].Name);
        Assert.Equal("ss://recreate-v2", liveRecreateSub.Raw);

        static void CopyDir(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (var file in Directory.EnumerateFiles(src))
                File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
            foreach (var subDir in Directory.EnumerateDirectories(src))
                CopyDir(subDir, Path.Combine(dst, Path.GetFileName(subDir)));
        }
    }

    [Fact]
    public void AppStore_GetSubscription_LockedConfigDuringLazyDnsUpgrade_AndAtomicRevisionsWork()
    {
        var dir = Path.Combine(_tempDir, "lazy-dns-lock");
        Directory.CreateDirectory(Path.Combine(dir, "profiles"));

        File.WriteAllText(Path.Combine(dir, "profiles", "dns-sub.json"), """
            {
              "nodes": [
                { "name": "HK-DNS", "type": "ss", "server": "1.1.1.1", "port": 8388, "cipher": "aes-128-gcm", "password": "pw" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(dir, "profiles", "dns-sub.raw"), """
            hosts:
              custom.internal: 10.0.0.5
            dns:
              nameserver:
                - https://1.1.1.1/dns-query
            proxies:
              - name: HK-DNS
                type: ss
                server: 1.1.1.1
                port: 8388
                cipher: aes-128-gcm
                password: pw
            """);
        File.WriteAllText(Path.Combine(dir, "config.json"), """
            {
              "schemaVersion": 4,
              "nextObjectGeneration": 0,
              "settingsRevision": 0,
              "selectionRevision": 0,
              "localRulesRevision": 0,
              "activeSub": "dns-sub",
              "subscriptions": [
                {
                  "id": "dns-sub",
                  "name": "DNS Upgrade Sub",
                  "format": "clash",
                  "objectGeneration": 0,
                  "metadataRevision": 0,
                  "sourceRevision": 0,
                  "contentRevision": 0,
                  "nodeCount": 1,
                  "dataFile": "dns-sub.json",
                  "rawFile": "dns-sub.raw"
                }
              ]
            }
            """);

        var store = new AppStore(dir);
        Assert.Equal(1, store.SettingsRevision);
        Assert.Equal(1, store.SelectionRevision);
        Assert.Equal(1, store.LocalRulesRevision);
        var meta = store.GetSubscriptionMetadata("dns-sub")!;
        Assert.Equal(1, meta.ObjectGeneration);
        Assert.Equal(1, meta.MetadataRevision);
        Assert.Equal(1, meta.SourceRevision);
        Assert.Equal(1, meta.ContentRevision);

        var mutVerBefore = store.StoreMutationVersion;
        var filesBefore = Directory.GetFiles(store.ProfilesDirectory).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        using (new FileStream(store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var hydrated = store.GetSubscription("dns-sub", includeRaw: false);
            Assert.NotNull(hydrated);
            Assert.NotNull(hydrated!.ClashDns);
            Assert.Contains("https://1.1.1.1/dns-query", hydrated.ClashDns!.Nameserver);
            Assert.True(hydrated.ClashHosts.TryGetValue("custom.internal", out var ips));
            Assert.Contains("10.0.0.5", ips!);
            Assert.Equal(mutVerBefore, store.StoreMutationVersion);
            var filesWhileLocked = Directory.GetFiles(store.ProfilesDirectory).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToArray();
            Assert.Equal(filesBefore, filesWhileLocked);
        }

        // Once unlocked and cache trimmed, lazy DNS upgrade persists cleanly
        store.TrimMemoryCache();
        var upgraded = store.GetSubscription("dns-sub", includeRaw: false);
        Assert.NotNull(upgraded?.ClashDns);
        Assert.Equal(mutVerBefore + 1, store.StoreMutationVersion);

        // Verify atomic CommitProfileActivation, CommitRoutingSelection, and revision counters
        var sub2 = store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-2",
            Name = "Second",
            Format = "links",
            Nodes = [new ProxyNode { Name = "JP-1", Type = "ss", Server = "2.2.2.2", Port = 8388, Cipher = "aes-128-gcm", Password = "pw2" }]
        });
        Assert.True(sub2.ObjectGeneration >= 2);

        var selRev0 = store.SelectionRevision;
        var mutBeforeSel = store.StoreMutationVersion;
        store.CommitRoutingSelection("🧠 Smart", new ManagedNodeOverride { Name = "HK-DNS", ProfileId = "dns-sub", Group = AppConstants.SmartGroup }, updateOverride: true);
        Assert.Equal(mutBeforeSel + 1, store.StoreMutationVersion);
        Assert.Equal(selRev0 + 1, store.SelectionRevision);
        Assert.Equal("🧠 Smart", store.SelectedNode);
        Assert.Equal("HK-DNS", store.GetNodeOverride()?.Name);

        var mutBeforeAct = store.StoreMutationVersion;
        store.CommitProfileActivation("sub-2", clearIncompatibleOverride: true);
        Assert.Equal(mutBeforeAct + 1, store.StoreMutationVersion);
        Assert.Equal(selRev0 + 2, store.SelectionRevision);
        Assert.Equal("sub-2", store.ActiveSubId);
        Assert.Null(store.GetNodeOverride());

        var setRev = store.SettingsRevision;
        store.UpdateSettings(s => s.Theme = "dark");
        Assert.Equal(setRev + 1, store.SettingsRevision);

        var lrRev = store.LocalRulesRevision;
        store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "lr-rev", Name = "Rev Rule", Mode = "structured", MatchType = "domain_suffix", Values = ["rev.test"], Target = "proxy"
        });
        Assert.Equal(lrRev + 1, store.LocalRulesRevision);
        Assert.True(store.RemoveLocalRule("lr-rev"));
        Assert.Equal(lrRev + 2, store.LocalRulesRevision);
    }

    [Fact]
    public void TransactionJournal_LifecycleRetryCapRedactionAndPayloadProtection()
    {
        var dir = Path.Combine(_tempDir, "tx-journal");
        Directory.CreateDirectory(dir);
        var store = new AppStore(dir);
        var journal = new TransactionJournal(dir);

        Assert.Empty(journal.ListPending());
        Assert.True(TransactionJournal.TryGetProtectedPayloadFiles(dir, out var initProtected));
        Assert.Empty(initProtected);

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-j",
            Name = "Journal Sub",
            Format = "links",
            Nodes = [new ProxyNode { Name = "N1", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw1" }],
            Raw = "ss://j-v1"
        });
        var v1Files = Directory.GetFiles(store.ProfilesDirectory).Select(Path.GetFileName).OfType<string>().ToArray();
        Assert.Equal(2, v1Files.Length);
        var v1Digests = v1Files.ToDictionary(static f => f, f => FileUtils.Sha256File(Path.Combine(store.ProfilesDirectory, f)), StringComparer.OrdinalIgnoreCase);

        var tx = journal.Begin(
            operationType: "profile_refresh",
            resourceId: "sub-j",
            previousValue: "rev-1",
            targetValue: "rev-2",
            phase: "staging",
            protectedFiles: v1Files);
        Assert.False(string.IsNullOrWhiteSpace(tx.TransactionId));
        Assert.Equal("staging", tx.Phase);
        Assert.Equal(0, tx.RetryCount);

        Assert.True(journal.UpdatePhase(tx.TransactionId, "applying"));
        Assert.True(journal.TryIncrementRetry(tx.TransactionId, maxRetries: 2));
        Assert.True(journal.TryIncrementRetry(tx.TransactionId, maxRetries: 2));
        Assert.False(journal.TryIncrementRetry(tx.TransactionId, maxRetries: 2));

        // Reload fresh TransactionJournal instance to verify persistence
        var reloadedJournal = new TransactionJournal(dir);
        var pending = Assert.Single(reloadedJournal.ListPending());
        Assert.Equal(tx.TransactionId, pending.TransactionId);
        Assert.Equal("applying", pending.Phase);
        Assert.Equal(2, pending.RetryCount);
        Assert.True(TransactionJournal.TryGetProtectedPayloadFiles(dir, out var protectedSet));
        foreach (var f in v1Files) Assert.Contains(f, protectedSet);

        // Sensitive URLs, credentials, and multi-line raw YAML must never be persisted to pending-transactions.json
        var sensitiveTx = journal.Begin(
            operationType: "sanitize_check",
            resourceId: "https://user:pass@airport.test/sub?token=secret123",
            previousValue: "password=hunter2",
            targetValue: "proxies:\n  - name: raw-yaml-secret",
            phase: "started");
        var rawJournalText = File.ReadAllText(journal.JournalPath);
        Assert.DoesNotContain("airport.test", rawJournalText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret123", rawJournalText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hunter2", rawJournalText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("raw-yaml-secret", rawJournalText, StringComparison.OrdinalIgnoreCase);
        Assert.True(journal.Complete(sensitiveTx.TransactionId));

        // Update AND delete+same-ID recreate while journal protects unhashed v1 payloads must not delete or overwrite v1 files
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-j",
            Name = "Journal Sub",
            Format = "links",
            Nodes = [new ProxyNode { Name = "N2", Type = "ss", Server = "2.2.2.2", Port = 8388, Cipher = "aes-128-gcm", Password = "pw2" }],
            Raw = "ss://j-v2"
        });
        Assert.True(store.RemoveSubscription("sub-j"));
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-j",
            Name = "Journal Sub V3",
            Format = "links",
            Nodes = [new ProxyNode { Name = "N3", Type = "ss", Server = "3.3.3.3", Port = 8388, Cipher = "aes-128-gcm", Password = "pw3" }],
            Raw = "ss://j-v3"
        });
        Assert.False(store.IsBackupDegraded);
        store.PruneOrphanPayloads();
        foreach (var (f, digest) in v1Digests)
        {
            var full = Path.Combine(store.ProfilesDirectory, f);
            Assert.True(File.Exists(full), $"Expected journal-protected payload to remain: {f}");
            Assert.Equal(digest, FileUtils.Sha256File(full));
        }

        // Completing the transaction releases payload protection so pruning cleans up v1 files
        Assert.True(journal.Complete(tx.TransactionId));
        Assert.False(journal.Complete(tx.TransactionId));
        Assert.Empty(journal.ListPending());
        Assert.True(TransactionJournal.TryGetProtectedPayloadFiles(dir, out var finalProtected));
        Assert.Empty(finalProtected);
        store.PruneOrphanPayloads();
        foreach (var f in v1Files) Assert.False(File.Exists(Path.Combine(store.ProfilesDirectory, f)));
    }

    [Fact]
    public void BackupService_PrepareCommitSymmetricalLimitsAndExact64MiBBoundary()
    {
        var dir = Path.Combine(_tempDir, "backup-prepare-symmetry");
        Directory.CreateDirectory(dir);
        var store = new AppStore(dir);
        var history = new ProfileHistoryStore(dir);
        var backups = new BackupService(store, history);

        // 1. PrepareRestore / CommitPreparedRestore flow & single-use enforcement
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-prep",
            Name = "Prep Sub",
            Format = "links",
            Nodes = [new ProxyNode { Name = "HK-01", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw1" }],
            ClashProxyProviders = new Dictionary<string, Dictionary<string, System.Text.Json.JsonElement>>(StringComparer.Ordinal)
            {
                ["bad-provider"] = new(StringComparer.Ordinal) { ["type"] = System.Text.Json.JsonSerializer.SerializeToElement("ftp") }
            },
            Raw = "ss://prep-v1"
        });
        // Malformed provider was normalized away on save so export/import round-trips cleanly
        Assert.Empty(store.GetSubscription("sub-prep")!.ClashProxyProviders);

        var prepFile = Path.Combine(dir, "prep-backup.json");
        backups.ExportBackup(prepFile);

        // Tampered file fails during PrepareRestore without touching store
        var badSel = backups.SelectBackupFile(prepFile);
        var tamperedCopy = File.ReadAllText(prepFile);
        File.AppendAllText(prepFile, " ");
        Assert.Throws<InvalidOperationException>(() => backups.PrepareRestore(badSel.Token));
        File.WriteAllText(prepFile, tamperedCopy);

        // Valid PrepareRestore inspects document without mutating store, then CommitPreparedRestore applies atomically
        store.RemoveSubscription("sub-prep");
        Assert.Empty(store.ListSubscriptions());
        var goodSel = backups.SelectBackupFile(prepFile);
        var prepared = backups.PrepareRestore(goodSel.Token);
        Assert.Equal(goodSel.Token, prepared.Token);
        Assert.Equal(prepFile, prepared.FilePath);
        Assert.False(string.IsNullOrWhiteSpace(prepared.Digest));
        Assert.Single(prepared.Document.Data.Subscriptions);
        Assert.Empty(store.ListSubscriptions()); // Not applied yet

        var epochBefore = store.StoreEpoch;
        backups.CommitPreparedRestore(prepared);
        Assert.Equal(epochBefore + 1, store.StoreEpoch);
        Assert.Single(store.ListSubscriptions());
        Assert.Throws<InvalidOperationException>(() => backups.CommitPreparedRestore(prepared));

        // 2. Oversized ID (> 256) rejected symmetrically by AppStore and BackupService
        var overId = new string('x', AppStore.MaxIdLength + 1);
        Assert.Throws<ArgumentException>(() => store.SaveSubscription(new HydratedSubscription
        {
            Id = overId, Name = "OverId", Nodes = [new ProxyNode { Name = "N1", Type = "ss", Server = "1.1.1.1", Port = 8388 }]
        }));
        Assert.Throws<ArgumentException>(() => store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = overId, Name = "OverCrs", Rules = ["DOMAIN-SUFFIX,a.com,DIRECT"]
        }));
        Assert.Throws<ArgumentException>(() => store.SaveLocalRule(new LocalRuleRecord
        {
            Id = overId, Name = "OverLr", Mode = "structured", MatchType = "domain_suffix", Values = ["a.com"], Target = "direct"
        }));
        var overIdBackup = Path.Combine(dir, "over-id-backup.json");
        File.WriteAllText(overIdBackup,
            "{\"kind\":\"dart-network-control-backup\",\"schemaVersion\":1,\"data\":{\"subscriptions\":[{\"id\":\"" + overId + "\",\"name\":\"Bad\",\"nodes\":[]}],\"customRuleSets\":[],\"localRules\":[]}}");
        Assert.Throws<InvalidDataException>(() => BackupService.LoadAndValidateBackup(overIdBackup));

        // 3. Collection cap symmetry (exact MaxSubscriptions=500 succeeds; 501st rejected by both AppStore and BackupService)
        var capDir = Path.Combine(_tempDir, "backup-cap-symmetry");
        var capStore = new AppStore(capDir);
        var capBackups = new BackupService(capStore, new ProfileHistoryStore(capDir));
        var subs500 = Enumerable.Range(0, AppStore.MaxSubscriptions).Select(i => new HydratedSubscription
        {
            Id = $"cap-sub-{i}",
            Name = $"Sub {i}",
            Format = "links",
            Nodes = [new ProxyNode { Name = $"N-{i}", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "p" }]
        }).ToList();
        capStore.ReplaceSnapshot(new BackupData { Subscriptions = subs500 });
        Assert.Equal(AppStore.MaxSubscriptions, capStore.ListSubscriptions().Count);

        // 501st subscription rejected by AppStore
        Assert.Throws<InvalidOperationException>(() => capStore.SaveSubscription(new HydratedSubscription
        {
            Id = "cap-sub-overflow", Name = "Overflow", Format = "links",
            Nodes = [new ProxyNode { Name = "NO", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "p" }]
        }));
        // Export of exact 500 subscriptions succeeds and validates symmetrically
        var cap500Path = Path.Combine(capDir, "cap-500.json");
        capBackups.ExportBackup(cap500Path);
        var (capDoc, _) = BackupService.LoadAndValidateBackup(cap500Path);
        Assert.Equal(AppStore.MaxSubscriptions, capDoc.Data.Subscriptions.Count);

        // 501 subscriptions in backup JSON rejected by BackupService
        capDoc.Data.Subscriptions.Add(new HydratedSubscription { Id = "cap-sub-501", Name = "Sub 501", Nodes = [] });
        var cap501Path = Path.Combine(capDir, "cap-501.json");
        File.WriteAllText(cap501Path, System.Text.Json.JsonSerializer.Serialize(capDoc, Dart.Core.Serialization.DartJsonContext.Compact.BackupDocument));
        Assert.Throws<InvalidDataException>(() => BackupService.LoadAndValidateBackup(cap501Path));

        // 4. Exact 64 MiB (allowed) vs 64 MiB + 1 (rejected) on BOTH ExportBackup and LoadAndValidateBackup
        var exactDir = Path.Combine(_tempDir, "backup-exact-64mib");
        var exactStore = new AppStore(exactDir);
        var exactBackups = new BackupService(exactStore, new ProfileHistoryStore(exactDir));
        var fixedUpdatedAt = 1_700_000_000_000L;
        exactStore.SaveSubscription(new HydratedSubscription
        {
            Id = "exact-sub",
            Name = "Exact",
            Format = "links",
            UpdatedAt = fixedUpdatedAt,
            Nodes = [new ProxyNode { Name = "N1", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }],
            Raw = ""
        });
        var probePath = Path.Combine(exactDir, "probe.json");
        exactBackups.ExportBackup(probePath);
        var baseLen = new FileInfo(probePath).Length;
        // Raw="" serializes as `"raw": ""`, so adding N ASCII 'A' chars increases exported UTF-8 size by exact N bytes
        var padExact = (int)(BackupService.MaxBackupBytes - baseLen);
        Assert.True(padExact > 0);
        exactStore.SaveSubscription(new HydratedSubscription
        {
            Id = "exact-sub",
            Name = "Exact",
            Format = "links",
            UpdatedAt = fixedUpdatedAt,
            Nodes = [new ProxyNode { Name = "N1", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }],
            Raw = new string('A', padExact)
        });
        var exactPath = Path.Combine(exactDir, "exact-64mib.json");
        exactBackups.ExportBackup(exactPath);
        Assert.Equal(BackupService.MaxBackupBytes, new FileInfo(exactPath).Length);
        var (exactLoaded, _) = BackupService.LoadAndValidateBackup(exactPath);
        Assert.Equal(padExact, exactLoaded.Data.Subscriptions[0].Raw!.Length);

        // Exactly 64 MiB + 1 byte on disk fails LoadAndValidateBackup
        var overImportPath = Path.Combine(exactDir, "over-64mib-import.json");
        File.Copy(exactPath, overImportPath, overwrite: true);
        using (var fs = new FileStream(overImportPath, FileMode.Append, FileAccess.Write, FileShare.None)) fs.WriteByte((byte)' ');
        Assert.Equal(BackupService.MaxBackupBytes + 1, new FileInfo(overImportPath).Length);
        Assert.Throws<InvalidDataException>(() => BackupService.LoadAndValidateBackup(overImportPath));

        // Exactly 64 MiB + 1 byte on ExportBackup fails without modifying existing exactPath
        exactStore.SaveSubscription(new HydratedSubscription
        {
            Id = "exact-sub",
            Name = "Exact",
            Format = "links",
            UpdatedAt = fixedUpdatedAt,
            Nodes = [new ProxyNode { Name = "N1", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }],
            Raw = new string('A', padExact + 1)
        });
        var exactHashBefore = FileUtils.Sha256File(exactPath);
        Assert.Throws<InvalidDataException>(() => exactBackups.ExportBackup(exactPath));
        Assert.Equal(BackupService.MaxBackupBytes, new FileInfo(exactPath).Length);
        Assert.Equal(exactHashBefore, FileUtils.Sha256File(exactPath));
    }

    [Fact]
    public void LocalRulesEngine_PlanQuickRuleMigration_PureKernelFreeScenarios()
    {
        // 1. Value normalization & validation across all 3 quick-rule match types
        Assert.Equal("sub.example.com", LocalRulesEngine.NormalizeQuickRuleValue("domain_suffix", "  Sub.Example.COM. "));
        Assert.Equal("example.org", LocalRulesEngine.NormalizeQuickRuleValue("DOMAIN_SUFFIX", "[example.org]"));
        Assert.Throws<ArgumentException>(() => LocalRulesEngine.NormalizeQuickRuleValue("domain_suffix", "1.2.3.4"));
        Assert.Throws<ArgumentException>(() => LocalRulesEngine.NormalizeQuickRuleValue("domain_suffix", "::1"));
        Assert.Throws<ArgumentException>(() => LocalRulesEngine.NormalizeQuickRuleValue("domain_suffix", "   "));

        Assert.Equal("1.1.1.1/32", LocalRulesEngine.NormalizeQuickRuleValue("ip_cidr", " 1.1.1.1 "));
        Assert.Equal("2001:db8::1/128", LocalRulesEngine.NormalizeQuickRuleValue("ip_cidr", "[2001:db8::1]"));
        Assert.Equal("fe80::1/128", LocalRulesEngine.NormalizeQuickRuleValue("ip_cidr", "fe80::1%eth0"));
        Assert.Equal("10.0.0.0/8", LocalRulesEngine.NormalizeQuickRuleValue("ip_cidr", " 10.0.0.0/8 "));
        Assert.Throws<ArgumentException>(() => LocalRulesEngine.NormalizeQuickRuleValue("ip_cidr", "not-an-ip"));
        Assert.Throws<ArgumentException>(() => LocalRulesEngine.PlanQuickRuleMigration([], "ip_cidr", "10.0.0.1/99", "direct"));

        Assert.Equal("chrome.exe", LocalRulesEngine.NormalizeQuickRuleValue("process_name", @"C:\Program Files\Demo\chrome.exe"));
        Assert.Equal("curl.exe", LocalRulesEngine.NormalizeQuickRuleValue("process_name", "  curl.exe  "));
        Assert.Throws<ArgumentException>(() => LocalRulesEngine.NormalizeQuickRuleValue("process_name", "   "));
        Assert.Throws<ArgumentException>(() => LocalRulesEngine.NormalizeQuickRuleValue("process_name", @"C:\Dir\"));
        Assert.Throws<ArgumentException>(() => LocalRulesEngine.NormalizeQuickRuleValue("ip_asn", "13335"));

        // 2. Group names & summary formatting (EN & ZH, including space after IP in ZH)
        Assert.Equal("Quick Rules · Domain Direct", LocalRulesEngine.BuildQuickRuleGroupName("domain_suffix", "direct", isEn: true));
        Assert.Equal("快捷规则 · 域名直连", LocalRulesEngine.BuildQuickRuleGroupName("domain_suffix", "direct", isEn: false));
        Assert.Equal("快捷规则 · IP 直连", LocalRulesEngine.BuildQuickRuleGroupName("ip_cidr", "direct", isEn: false));
        Assert.Equal("Quick Rules · Process Reject", LocalRulesEngine.BuildQuickRuleGroupName("process_name", "reject", isEn: true));
        Assert.Equal("DOMAIN-SUFFIX, example.com → Direct", LocalRulesEngine.FormatQuickRuleSummary("domain_suffix", "example.com", "direct", isEn: true));
        Assert.Equal("IP-CIDR, 1.1.1.1/32 → 直连", LocalRulesEngine.FormatQuickRuleSummary("ip_cidr", "1.1.1.1/32", "direct", isEn: false));

        // 3. Pure priority selection & disabled group isolation (input list must never be mutated)
        var disabledQuick = new LocalRuleRecord
        {
            Id = "quick-domain_suffix-direct", Name = "Disabled Quick", Mode = "structured",
            MatchType = "domain_suffix", Target = "direct", Values = ["old.example.org"], Enabled = false
        };
        var disabledQuick2 = new LocalRuleRecord
        {
            Id = "quick-domain_suffix-direct-2", Name = "Disabled Quick 2", Mode = "structured",
            MatchType = "domain_suffix", Target = "direct", Values = ["old2.example.org"], Enabled = false
        };
        var planFresh = LocalRulesEngine.PlanQuickRuleMigration([disabledQuick, disabledQuick2], "domain_suffix", "new.example.org", "direct", isEn: true);
        Assert.True(planFresh.Changed);
        Assert.True(planFresh.TargetIsNew);
        Assert.Equal("quick-domain_suffix-direct-3", planFresh.TargetRule.Id);
        Assert.Equal("Quick Rules · Domain Direct", planFresh.TargetRule.Name);
        Assert.True(planFresh.TargetRule.Enabled);
        Assert.Equal(["new.example.org"], planFresh.TargetRule.Values);
        Assert.Empty(planFresh.RemovedRuleIds);
        Assert.Empty(planFresh.UpdatedSourceRules);
        Assert.False(disabledQuick.Enabled);
        Assert.Equal(["old.example.org"], disabledQuick.Values);

        // Priority: exact quick > prefixed quick > custom enabled
        var customEnabled = new LocalRuleRecord
        {
            Id = "custom-direct", Name = "Custom Direct", Mode = "structured",
            MatchType = "domain_suffix", Target = "direct", Values = ["c.example.org"], Enabled = true
        };
        var prefixedEnabled = new LocalRuleRecord
        {
            Id = "quick-domain_suffix-direct-2", Name = "Prefixed Quick", Mode = "structured",
            MatchType = "domain_suffix", Target = "direct", Values = ["p.example.org"], Enabled = true
        };
        var exactEnabled = new LocalRuleRecord
        {
            Id = "quick-domain_suffix-direct", Name = "Exact Quick", Mode = "structured",
            MatchType = "domain_suffix", Target = "direct", Values = ["e.example.org"], Enabled = true
        };

        var planPrefixed = LocalRulesEngine.PlanQuickRuleMigration([disabledQuick, customEnabled, prefixedEnabled], "domain_suffix", "x.example.org", "direct");
        Assert.False(planPrefixed.TargetIsNew);
        Assert.Equal("quick-domain_suffix-direct-2", planPrefixed.TargetRule.Id);
        Assert.Equal(["x.example.org", "p.example.org"], planPrefixed.TargetRule.Values);
        Assert.Equal(["p.example.org"], prefixedEnabled.Values); // input not mutated

        var planExact = LocalRulesEngine.PlanQuickRuleMigration([customEnabled, prefixedEnabled, exactEnabled], "domain_suffix", "x.example.org", "direct");
        Assert.Equal("quick-domain_suffix-direct", planExact.TargetRule.Id);
        Assert.Equal(["x.example.org", "e.example.org"], planExact.TargetRule.Values);

        var planCustom = LocalRulesEngine.PlanQuickRuleMigration([disabledQuick, customEnabled], "domain_suffix", "x.example.org", "direct");
        Assert.Equal("custom-direct", planCustom.TargetRule.Id);
        Assert.Equal(["x.example.org", "c.example.org"], planCustom.TargetRule.Values);

        // Already present in enabled target with no conflicts => idempotent no-op
        var planNoop = LocalRulesEngine.PlanQuickRuleMigration([customEnabled], "domain_suffix", "C.EXAMPLE.ORG", "direct");
        Assert.False(planNoop.Changed);
        Assert.False(planNoop.TargetIsNew);
        Assert.Equal("custom-direct", planNoop.TargetRule.Id);
        Assert.Empty(planNoop.RemovedRuleIds);
        Assert.Empty(planNoop.UpdatedSourceRules);

        // Already present in enabled target WITH conflicting enabled source => removes conflict without duplicating target
        var conflictEnabled = new LocalRuleRecord
        {
            Id = "conflict-reject", Name = "Conflict Reject", Mode = "structured",
            MatchType = "domain_suffix", Target = "reject", Values = ["c.example.org", "stay.example.org"], Enabled = true
        };
        var planResolveConflict = LocalRulesEngine.PlanQuickRuleMigration([customEnabled, conflictEnabled], "domain_suffix", "c.example.org", "direct");
        Assert.True(planResolveConflict.Changed);
        Assert.False(planResolveConflict.TargetIsNew);
        Assert.Equal(["c.example.org"], planResolveConflict.TargetRule.Values);
        var updatedConflict = Assert.Single(planResolveConflict.UpdatedSourceRules);
        Assert.Equal("conflict-reject", updatedConflict.Id);
        Assert.Equal(["stay.example.org"], updatedConflict.Values);
        Assert.Equal(["c.example.org", "stay.example.org"], conflictEnabled.Values); // pure: input untouched
    }

    [Fact]
    public void AppStore_ApplyQuickLocalRule_PreservesDisabledGroupsAndIsIdempotent()
    {
        // Case 1: Disabled group with canonical quick ID ("quick-domain_suffix-direct") must NEVER be re-enabled or modified
        var dirA = Path.Combine(_tempDir, "quick-disabled-canonical");
        var storeA = new AppStore(dirA);
        storeA.SaveLocalRule(new LocalRuleRecord
        {
            Id = "quick-domain_suffix-direct", Name = "Old Quick Direct", Mode = "structured",
            MatchType = "domain_suffix", Target = "direct", Values = ["old.example.org"], Enabled = false
        });

        var resA = storeA.ApplyQuickLocalRule("domain_suffix", "new.example.org", "direct", isEn: true);
        Assert.True(resA.Plan.Changed);
        Assert.True(resA.Plan.TargetIsNew);
        Assert.Equal("quick-domain_suffix-direct-2", resA.Plan.TargetRule.Id);

        void AssertStateA(AppStore s)
        {
            var rules = s.ListLocalRules();
            Assert.Equal(2, rules.Count);
            var oldGrp = Assert.Single(rules, r => r.Id == "quick-domain_suffix-direct");
            Assert.False(oldGrp.Enabled);
            Assert.Equal("Old Quick Direct", oldGrp.Name);
            Assert.Equal(["old.example.org"], oldGrp.Values);

            var newGrp = Assert.Single(rules, r => r.Id == "quick-domain_suffix-direct-2");
            Assert.True(newGrp.Enabled);
            Assert.Equal("direct", newGrp.Target);
            Assert.Equal(["new.example.org"], newGrp.Values);

            var lines = LocalRulesEngine.BuildRuleLines(rules);
            Assert.Contains("DOMAIN-SUFFIX,new.example.org,DIRECT", lines);
            Assert.DoesNotContain(lines, l => l.Contains("old.example.org", StringComparison.OrdinalIgnoreCase));
        }
        AssertStateA(storeA);
        AssertStateA(new AppStore(dirA));

        // Case 2: Disabled group with custom ID containing old.example.org must stay untouched
        var dirB = Path.Combine(_tempDir, "quick-disabled-custom");
        var storeB = new AppStore(dirB);
        storeB.SaveLocalRule(new LocalRuleRecord
        {
            Id = "custom-disabled-direct", Name = "Paused Direct", Mode = "structured",
            MatchType = "domain_suffix", Target = "direct", Values = ["old.example.org"], Enabled = false
        });

        var resB = storeB.ApplyQuickLocalRule("domain_suffix", "new.example.org", "direct");
        Assert.True(resB.Plan.Changed);
        Assert.True(resB.Plan.TargetIsNew);
        Assert.Equal("quick-domain_suffix-direct", resB.Plan.TargetRule.Id);

        void AssertStateB(AppStore s)
        {
            var rules = s.ListLocalRules();
            Assert.Equal(2, rules.Count);
            var disabled = Assert.Single(rules, r => r.Id == "custom-disabled-direct");
            Assert.False(disabled.Enabled);
            Assert.Equal("Paused Direct", disabled.Name);
            Assert.Equal(["old.example.org"], disabled.Values);

            var enabled = Assert.Single(rules, r => r.Id == "quick-domain_suffix-direct");
            Assert.True(enabled.Enabled);
            Assert.Equal(["new.example.org"], enabled.Values);

            var lines = LocalRulesEngine.BuildRuleLines(rules);
            Assert.Contains("DOMAIN-SUFFIX,new.example.org,DIRECT", lines);
            Assert.DoesNotContain(lines, l => l.Contains("old.example.org", StringComparison.OrdinalIgnoreCase));
        }
        AssertStateB(storeB);
        AssertStateB(new AppStore(dirB));

        // Case 3: Both enabled & disabled matching groups exist => update only enabled; duplicate is idempotent no-op
        var dirC = Path.Combine(_tempDir, "quick-both-and-idempotent");
        var storeC = new AppStore(dirC);
        storeC.SaveLocalRule(new LocalRuleRecord
        {
            Id = "quick-domain_suffix-direct", Name = "Paused Quick Direct", Mode = "structured",
            MatchType = "domain_suffix", Target = "direct", Values = ["old.example.org"], Enabled = false
        });
        storeC.SaveLocalRule(new LocalRuleRecord
        {
            Id = "enabled-custom-direct", Name = "Active Direct", Mode = "structured",
            MatchType = "domain_suffix", Target = "direct", Values = ["keep.example.org"], Enabled = true
        });

        var revBeforeAdd = storeC.LocalRulesRevision;
        var addRes = storeC.ApplyQuickLocalRule("domain_suffix", "new.example.org", "direct");
        Assert.True(addRes.Plan.Changed);
        Assert.False(addRes.Plan.TargetIsNew);
        Assert.Equal("enabled-custom-direct", addRes.Plan.TargetRule.Id);
        Assert.Equal(revBeforeAdd + 1, addRes.LocalRulesRevision);
        Assert.Equal(revBeforeAdd + 1, storeC.LocalRulesRevision);

        // Duplicate addition (case-insensitive) => no-op, no duplicate entry, no revision or mutation bump
        var revBeforeDup = storeC.LocalRulesRevision;
        var mutBeforeDup = storeC.StoreMutationVersion;
        var dupRes = storeC.ApplyQuickLocalRule("domain_suffix", "NEW.EXAMPLE.ORG", "direct");
        Assert.False(dupRes.Plan.Changed);
        Assert.Equal(revBeforeDup, dupRes.LocalRulesRevision);
        Assert.Equal(revBeforeDup, storeC.LocalRulesRevision);
        Assert.Equal(mutBeforeDup, storeC.StoreMutationVersion);

        // Conflicting disabled group must not be modified when adding same domain to reject
        var rejRes = storeC.ApplyQuickLocalRule("domain_suffix", "old.example.org", "reject");
        Assert.True(rejRes.Plan.Changed);
        Assert.Empty(rejRes.Plan.RemovedRuleIds);
        Assert.Empty(rejRes.Plan.UpdatedSourceRules);

        void AssertStateC(AppStore s)
        {
            var rules = s.ListLocalRules();
            Assert.Equal(3, rules.Count);
            var disabled = Assert.Single(rules, r => r.Id == "quick-domain_suffix-direct");
            Assert.False(disabled.Enabled);
            Assert.Equal(["old.example.org"], disabled.Values);

            var activeDirect = Assert.Single(rules, r => r.Id == "enabled-custom-direct");
            Assert.True(activeDirect.Enabled);
            Assert.Equal(["new.example.org", "keep.example.org"], activeDirect.Values);

            var activeReject = Assert.Single(rules, r => r.Id == "quick-domain_suffix-reject");
            Assert.True(activeReject.Enabled);
            Assert.Equal(["old.example.org"], activeReject.Values);
        }
        AssertStateC(storeC);
        AssertStateC(new AppStore(dirC));
    }

    [Fact]
    public void AppStore_ApplyQuickLocalRule_AtomicMigrationAndFaultRollback()
    {
        var dir = Path.Combine(_tempDir, "quick-atomic-migration");
        var store = new AppStore(dir);
        store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "src-single", Name = "Single Direct", Mode = "structured",
            MatchType = "domain_suffix", Target = "direct", Values = ["solo.example.org"], Enabled = true
        });
        store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "src-multi", Name = "Multi Direct", Mode = "structured",
            MatchType = "domain_suffix", Target = "direct", Values = ["hop.example.org", "keep.example.org"], Enabled = true
        });
        store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "quick-domain_suffix-reject", Name = "Disabled Reject", Mode = "structured",
            MatchType = "domain_suffix", Target = "reject", Values = ["paused-reject.example.org"], Enabled = false
        });
        store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "text-unrelated", Name = "Raw Text", Mode = "text",
            Rules = ["DOMAIN-SUFFIX,unrelated.example.org,DIRECT"], Enabled = true
        });
        store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "ip-unrelated", Name = "IP Direct", Mode = "structured",
            MatchType = "ip_cidr", Target = "direct", Values = ["10.0.0.0/8"], Enabled = true
        });

        static string FingerprintRules(IEnumerable<LocalRuleRecord> rules) => string.Join('|', rules.Select(static r =>
            $"{r.Id}:{r.Name}:{r.Mode}:{r.MatchType}:{r.Target}:{r.Enabled}:[{string.Join(',', r.Values)}]:[{string.Join(';', r.Rules)}]"));

        var baselineSnap = FingerprintRules(store.ListLocalRules());
        var baselineRev = store.LocalRulesRevision;
        var baselineMut = store.StoreMutationVersion;

        // Fault injection (a): failure right after source mutation and before target write/commit must roll back completely
        Assert.Throws<InvalidOperationException>(() => store.ApplyQuickLocalRule(
            "domain_suffix", "hop.example.org", "reject",
            afterSourceMutatedHookForTest: () => throw new InvalidOperationException("Simulated crash after source mutation")));
        Assert.Equal(baselineRev, store.LocalRulesRevision);
        Assert.Equal(baselineMut, store.StoreMutationVersion);
        Assert.Equal(baselineSnap, FingerprintRules(store.ListLocalRules()));
        var reloadedAfterFaultA = new AppStore(dir);
        Assert.Equal(baselineRev, reloadedAfterFaultA.LocalRulesRevision);
        Assert.Equal(baselineSnap, FingerprintRules(reloadedAfterFaultA.ListLocalRules()));

        // Fault injection (b): disk persistence failure before WriteTextAtomic(ConfigPath) must roll back completely
        store.BeforePersistIndexHookForTest = () => throw new IOException("Simulated disk write failure");
        try
        {
            Assert.Throws<IOException>(() => store.ApplyQuickLocalRule("domain_suffix", "hop.example.org", "reject"));
        }
        finally
        {
            store.BeforePersistIndexHookForTest = null;
        }
        Assert.Equal(baselineRev, store.LocalRulesRevision);
        Assert.Equal(baselineMut, store.StoreMutationVersion);
        Assert.Equal(baselineSnap, FingerprintRules(store.ListLocalRules()));
        var reloadedAfterFaultB = new AppStore(dir);
        Assert.Equal(baselineRev, reloadedAfterFaultB.LocalRulesRevision);
        Assert.Equal(baselineSnap, FingerprintRules(reloadedAfterFaultB.ListLocalRules()));

        // Migration 1: multi-domain source (remaining untouched) + target existed only as disabled group
        var mig1 = store.ApplyQuickLocalRule("domain_suffix", "hop.example.org", "reject");
        Assert.True(mig1.Plan.Changed);
        Assert.True(mig1.Plan.TargetIsNew);
        Assert.Equal("quick-domain_suffix-reject-2", mig1.Plan.TargetRule.Id);
        Assert.Equal(baselineRev + 1, mig1.LocalRulesRevision);
        Assert.Equal(baselineRev + 1, store.LocalRulesRevision);
        Assert.Equal(baselineMut + 1, store.StoreMutationVersion);

        var afterMig1 = store.ListLocalRules();
        Assert.Equal(["keep.example.org"], Assert.Single(afterMig1, r => r.Id == "src-multi").Values);
        var disabledReject = Assert.Single(afterMig1, r => r.Id == "quick-domain_suffix-reject");
        Assert.False(disabledReject.Enabled);
        Assert.Equal(["paused-reject.example.org"], disabledReject.Values);
        var activeReject = Assert.Single(afterMig1, r => r.Id == "quick-domain_suffix-reject-2");
        Assert.True(activeReject.Enabled);
        Assert.Equal(["hop.example.org"], activeReject.Values);

        // Migration 2: single-domain source (source deleted) -> merges into active quick-domain_suffix-reject-2
        var mig2 = store.ApplyQuickLocalRule("domain_suffix", "solo.example.org", "reject");
        Assert.True(mig2.Plan.Changed);
        Assert.False(mig2.Plan.TargetIsNew);
        Assert.Equal(["src-single"], mig2.Plan.RemovedRuleIds);
        Assert.Equal(baselineRev + 2, mig2.LocalRulesRevision);
        Assert.Equal(baselineRev + 2, store.LocalRulesRevision);
        Assert.Equal(baselineMut + 2, store.StoreMutationVersion);

        var afterMig2 = store.ListLocalRules();
        Assert.DoesNotContain(afterMig2, r => r.Id == "src-single");
        Assert.Equal(["solo.example.org", "hop.example.org"],
            Assert.Single(afterMig2, r => r.Id == "quick-domain_suffix-reject-2").Values);

        // Migration 3: target did not exist at all ("proxy") -> creates quick-domain_suffix-proxy cleanly
        var mig3 = store.ApplyQuickLocalRule("domain_suffix", "hop.example.org", "proxy");
        Assert.True(mig3.Plan.Changed);
        Assert.True(mig3.Plan.TargetIsNew);
        Assert.Equal("quick-domain_suffix-proxy", mig3.Plan.TargetRule.Id);
        Assert.Equal(baselineRev + 3, mig3.LocalRulesRevision);
        Assert.Equal(baselineRev + 3, store.LocalRulesRevision);
        Assert.Equal(baselineMut + 3, store.StoreMutationVersion);

        // Verify unrelated groups untouched and full state survives reload
        var finalSnap = FingerprintRules(store.ListLocalRules());
        var reloadedFinal = new AppStore(dir);
        Assert.Equal(baselineRev + 3, reloadedFinal.LocalRulesRevision);
        Assert.Equal(finalSnap, FingerprintRules(reloadedFinal.ListLocalRules()));
        var finalRules = reloadedFinal.ListLocalRules();
        Assert.Equal(["solo.example.org"], Assert.Single(finalRules, r => r.Id == "quick-domain_suffix-reject-2").Values);
        Assert.Equal(["hop.example.org"], Assert.Single(finalRules, r => r.Id == "quick-domain_suffix-proxy").Values);
        Assert.Equal(["DOMAIN-SUFFIX,unrelated.example.org,DIRECT"], Assert.Single(finalRules, r => r.Id == "text-unrelated").Rules);
        Assert.Equal(["10.0.0.0/8"], Assert.Single(finalRules, r => r.Id == "ip-unrelated").Values);
    }

    private sealed class NoopSystemProxyBackend : ISystemProxyBackend
    {
        private ProxyRegistrySnapshot _snap = new();
        public ProxyRegistrySnapshot ReadSnapshot() => new()
        {
            OwnedServer = _snap.OwnedServer,
            Enable = new() { Exists = _snap.Enable.Exists, Value = _snap.Enable.Value },
            Server = new() { Exists = _snap.Server.Exists, Value = _snap.Server.Value },
            Override = new() { Exists = _snap.Override.Exists, Value = _snap.Override.Value }
        };
        public void ApplyProxy(string server, string bypass) => _snap = new()
        {
            Enable = new() { Exists = true, Value = "1" },
            Server = new() { Exists = true, Value = server },
            Override = new() { Exists = true, Value = bypass }
        };
        public void RestoreSnapshot(ProxyRegistrySnapshot snapshot) => _snap = snapshot;
        public void DisableIfServerMatches(string server)
        {
            if (string.Equals(_snap.Server.Value, server, StringComparison.OrdinalIgnoreCase))
                _snap.Enable = new() { Exists = true, Value = "0" };
        }
    }

    [Fact]
    public async Task RuleService_QuickRuleMigration_LocalRuleRollback_AndRemoteSourceChangeCancellation()
    {
        var dir = Path.Combine(_tempDir, "rule-service-unit");
        var store = new AppStore(dir);
        var activeOrIntended = false;
        var commitCount = 0;
        var restartCalls = 0;
        var failNextRestart = false;
        Func<CancellationToken, Task>? customRestart = null;
        var recoverLabels = new List<string>();
        Func<string, string, int, CancellationToken, Task<List<string>>>? fetchRuleSet = null;

        var svc = new RuleService(store, new()
        {
            IsActiveOrIntended = () => activeOrIntended,
            IsShuttingDown = () => false,
            CommitMutationAsync = (_, _) => { Interlocked.Increment(ref commitCount); return Task.CompletedTask; },
            RestartCoreIfRunningAsync = async ct =>
            {
                Interlocked.Increment(ref restartCalls);
                if (customRestart != null) { await customRestart(ct); return; }
                if (failNextRestart) { failNextRestart = false; throw new InvalidOperationException("Simulated apply failure"); }
            },
            RecoverRunningCoreAfterRollbackAsync = (_, label) =>
            {
                lock (recoverLabels) recoverLabels.Add(label);
                return Task.CompletedTask;
            },
            FetchRemoteRuleSetAsync = (url, tgt, port, ct) =>
                fetchRuleSet != null ? fetchRuleSet(url, tgt, port, ct) : Task.FromResult(new List<string>())
        });

        // 1. Disabled group untouched by quick-add & cross-group migration commits in exactly 1 transaction
        store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "quick-domain_suffix-direct", Name = "Paused Quick Direct", Mode = "structured",
            MatchType = "domain_suffix", Target = "direct", Values = ["paused.example"], Enabled = false
        });
        store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "src-proxy", Name = "Source Proxy", Mode = "structured",
            MatchType = "domain_suffix", Target = "proxy", Values = ["move.example", "stay.example"], Enabled = true
        });

        var rev0 = store.LocalRulesRevision;
        var mut0 = store.StoreMutationVersion;
        var summary = await svc.AddQuickLocalRuleAsync("domain_suffix", "MOVE.EXAMPLE.", "direct");
        Assert.Equal("DOMAIN-SUFFIX, move.example → Direct", summary);
        Assert.Equal(rev0 + 1, store.LocalRulesRevision);
        Assert.Equal(mut0 + 1, store.StoreMutationVersion);
        Assert.Equal(1, Volatile.Read(ref commitCount));

        var rulesAfterQuick = store.ListLocalRules();
        var disabledGrp = Assert.Single(rulesAfterQuick, r => r.Id == "quick-domain_suffix-direct");
        Assert.False(disabledGrp.Enabled);
        Assert.Equal(["paused.example"], disabledGrp.Values);
        Assert.Equal(["stay.example"], Assert.Single(rulesAfterQuick, r => r.Id == "src-proxy").Values);
        var activeQuick = Assert.Single(rulesAfterQuick, r => r.Id == "quick-domain_suffix-direct-2");
        Assert.True(activeQuick.Enabled);
        Assert.Equal(["move.example"], activeQuick.Values);

        // Idempotent duplicate quick-add must not bump revision or trigger commit
        await svc.AddQuickLocalRuleAsync("domain_suffix", "move.example", "direct");
        Assert.Equal(rev0 + 1, store.LocalRulesRevision);
        Assert.Equal(mut0 + 1, store.StoreMutationVersion);
        Assert.Equal(1, Volatile.Read(ref commitCount));

        // 2. Local rule apply failure rolls back cleanly without duplicate commit
        activeOrIntended = true;
        var revBeforeAddFail = store.LocalRulesRevision;
        var mutBeforeAddFail = store.StoreMutationVersion;
        failNextRestart = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.SaveLocalRuleAsync(new LocalRuleRecord
        {
            Id = "transient-fail-rule", Name = "Should Rollback", Mode = "structured",
            MatchType = "domain_suffix", Target = "reject", Values = ["rollback.example"], Enabled = true
        }));
        Assert.DoesNotContain(store.ListLocalRules(), r => r.Id == "transient-fail-rule");
        // Exactly 1 save + 1 rollback removal = +2 revisions, zero duplicate commits
        Assert.Equal(revBeforeAddFail + 2, store.LocalRulesRevision);
        Assert.Equal(mutBeforeAddFail + 2, store.StoreMutationVersion);
        lock (recoverLabels) Assert.Equal(["local rule change"], recoverLabels);

        // Removal apply failure rolls back the deleted rule cleanly
        var revBeforeRmFail = store.LocalRulesRevision;
        failNextRestart = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.RemoveLocalRuleAsync("src-proxy"));
        Assert.Equal(["stay.example"], Assert.Single(store.ListLocalRules(), r => r.Id == "src-proxy").Values);
        Assert.Equal(revBeforeRmFail + 2, store.LocalRulesRevision);
        lock (recoverLabels) Assert.Equal(["local rule change", "local rule removal"], recoverLabels);

        // Concurrent local-rule revision bump during failed apply must NOT be clobbered by stale rollback
        var recoverCountBeforeConcurrent = recoverLabels.Count;
        customRestart = _ =>
        {
            store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "concurrent-winner", Name = "Winner", Mode = "structured",
                MatchType = "domain_suffix", Target = "direct", Values = ["winner.example"], Enabled = true
            });
            throw new InvalidOperationException("Apply failed after concurrent write");
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.SaveLocalRuleAsync(new LocalRuleRecord
        {
            Id = "interleaved-rule", Name = "Interleaved", Mode = "structured",
            MatchType = "domain_suffix", Target = "reject", Values = ["interleaved.example"], Enabled = true
        }));
        customRestart = null;
        Assert.Contains(store.ListLocalRules(), r => r.Id == "concurrent-winner");
        Assert.Contains(store.ListLocalRules(), r => r.Id == "interleaved-rule");
        Assert.Equal(recoverCountBeforeConcurrent, recoverLabels.Count);

        // 3a. Remote rule-set source change via SaveRemoteRuleSetAsync cancels in-flight refresh token immediately
        activeOrIntended = false;
        var crs = store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-cancel-test", Name = "Remote A", Url = "https://a.example/rules.txt",
            Target = "direct", Enabled = true, Rules = ["DOMAIN-SUFFIX,old.example,DIRECT"]
        });
        var fetch1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetch1SawCancel = false;
        fetchRuleSet = async (_, _, _, ct) =>
        {
            fetch1Entered.TrySetResult();
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); }
            catch (OperationCanceledException) { fetch1SawCancel = true; throw; }
            return ["DOMAIN-SUFFIX,stale.example,DIRECT"];
        };

        var refreshTask1 = svc.RefreshRemoteRuleSetAsync(crs.Id);
        await fetch1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var editedCrs = store.GetCustomRuleSet(crs.Id)!;
        editedCrs.Url = "https://b.example/rules.txt";
        await svc.SaveRemoteRuleSetAsync(editedCrs);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refreshTask1);
        Assert.True(fetch1SawCancel);
        var afterCancel = store.GetCustomRuleSet(crs.Id)!;
        Assert.Equal("https://b.example/rules.txt", afterCancel.Url);
        Assert.Equal(["DOMAIN-SUFFIX,old.example,DIRECT"], afterCancel.Rules);

        // 3b. Even if fetcher ignores cancellation, stale ticket with changed target/source throws OperationSupersededException
        var fetch2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFetch2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fetchRuleSet = async (_, _, _, _) =>
        {
            fetch2Entered.TrySetResult();
            await releaseFetch2.Task;
            return ["DOMAIN-SUFFIX,stale-ignored.example,DIRECT"];
        };

        var refreshTask2 = svc.RefreshRemoteRuleSetAsync(crs.Id);
        await fetch2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var crsTargetChange = store.GetCustomRuleSet(crs.Id)!;
        crsTargetChange.Target = "reject";
        store.SaveCustomRuleSet(crsTargetChange);
        releaseFetch2.TrySetResult();

        await Assert.ThrowsAsync<OperationSupersededException>(() => refreshTask2);
        var afterSuperseded = store.GetCustomRuleSet(crs.Id)!;
        Assert.Equal("reject", afterSuperseded.Target);
        Assert.Equal(["DOMAIN-SUFFIX,old.example,DIRECT"], afterSuperseded.Rules);
    }

    [Fact]
    public async Task SubscriptionNodeService_StaleRefreshTicket_RawVersionConflict_AndCustomNodeSavedNotApplied()
    {
        // Part A: Standalone SubscriptionNodeService stale refresh ticket rejection & source-change cancellation
        var unitDir = Path.Combine(_tempDir, "subnode-unit");
        var unitStore = new AppStore(unitDir);
        var unitHistory = new ProfileHistoryStore(unitDir);
        var unitTx = new TransactionJournal(unitDir);
        var unitRecovery = new RecoveryCoordinator(unitTx);
        using var unitOps = new OperationCoordinator();
        using var unitApi = new ClashApiClient();
        using var unitCore = new CoreManager(unitStore, unitDir);
        using var unitSysProxy = new SystemProxyService(unitStore, new NoopSystemProxyBackend());
        var unitConns = new ConnectionSnapshotService(unitApi);
        var unitTracker = new ConfigApplyTracker(ConfigInputSnapshot.Create(
            null, null, null, 0, 0, [], unitStore.GetSettings(), null, null));
        var unitRuntime = new RuntimeService(unitCore, unitApi, unitSysProxy, unitConns, unitOps, unitTracker);

        Func<string, int, CancellationToken, int, Task<FetchedSubscriptionResult>>? mockFetch = null;
        var unitSvc = new SubscriptionNodeService(unitStore, unitHistory, unitTx, unitRecovery, unitRuntime, unitTracker, new()
        {
            FetchSubscriptionAsync = (url, port, ct, fb) => mockFetch!(url, port, ct, fb)
        }, unitCore);

        var subUnit = unitStore.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-unit-1", Name = "Unit Sub", Url = "https://sub.example/v1", Format = "clash",
            Nodes = [new ProxyNode { Name = "V1-Node", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }],
            Raw = "proxies:\n  - { name: V1-Node, type: ss, server: 1.1.1.1, port: 8388, cipher: aes-128-gcm, password: pw }\n"
        });

        // 1a. Stale ticket rejected with OperationSupersededException when URL/source changed before commit
        var staleEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStale = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mockFetch = async (_, _, _, _) =>
        {
            staleEntered.TrySetResult();
            await releaseStale.Task;
            const string raw = "proxies:\n  - { name: Stale-Node, type: ss, server: 2.2.2.2, port: 8388, cipher: aes-128-gcm, password: pw }\n";
            return new FetchedSubscriptionResult { Raw = raw, Parsed = SubscriptionService.ParseContent(raw) };
        };

        var staleRefreshTask = unitSvc.RefreshSubscriptionAsync(subUnit.Id);
        await staleEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(unitStore.TryUpdateSubscriptionMetadata(subUnit.Id, e => e.Url = "https://sub.example/v2"));
        releaseStale.TrySetResult();

        await Assert.ThrowsAsync<OperationSupersededException>(() => staleRefreshTask);
        Assert.Equal("V1-Node", Assert.Single(unitStore.GetSubscription(subUnit.Id)!.Nodes).Name);
        Assert.False(unitHistory.Has(subUnit.Id));

        // 1b. UpdateSubscriptionMetadataAsync URL change cancels in-flight refresh immediately
        var cancelEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshSawCancel = false;
        mockFetch = async (_, _, ct, _) =>
        {
            cancelEntered.TrySetResult();
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); }
            catch (OperationCanceledException) { refreshSawCancel = true; throw; }
            return new FetchedSubscriptionResult();
        };

        var cancelRefreshTask = unitSvc.RefreshSubscriptionAsync(subUnit.Id);
        await cancelEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await unitSvc.UpdateSubscriptionMetadataAsync(subUnit.Id, "Unit Sub Renamed", "https://sub.example/v3", 60, false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelRefreshTask);
        Assert.True(refreshSawCancel);
        Assert.Equal("https://sub.example/v3", unitStore.GetSubscriptionMetadata(subUnit.Id)!.Url);
        Assert.Equal("V1-Node", Assert.Single(unitStore.GetSubscription(subUnit.Id)!.Nodes).Name);

        // Part B: DartController + SubscriptionNodeService integration for raw conflict & custom node save-first
        var ctrlDir = Path.Combine(_tempDir, "subnode-ctrl");
        using var ctrl = new DartController(ctrlDir, bundledBinDirectory: ctrlDir, proxyBackend: new NoopSystemProxyBackend());
        const string yamlOrig = "proxies:\n  - { name: Orig-Node, type: trojan, server: orig.example.com, port: 443, password: pw }\n";
        const string yamlBg = "proxies:\n  - { name: Bg-Node, type: trojan, server: bg.example.com, port: 443, password: pw }\n";
        const string yamlDraft = "proxies:\n  - { name: Draft-Node, type: trojan, server: draft.example.com, port: 443, password: pw }\n";

        var created = await ctrl.AddSubscriptionAsync("RawTest", yamlOrig);
        var editorOpenedHash = created.ConfigHash;
        Assert.False(string.IsNullOrWhiteSpace(editorOpenedHash));

        ctrl.AttachMockRunningCoreForTest(apiPort: 29211, initTopology: true);
        var allowReload = true;
        ctrl.HotReloadTestHook = (_, _, _, _) => Task.FromResult(allowReload);

        // Background update advances profile content & ConfigHash while editor is open
        var bgSaved = await ctrl.SaveRawSubscriptionContentAsync(created.Id, yamlBg);
        Assert.NotEqual(editorOpenedHash, bgSaved.ConfigHash);
        var revAfterBg = bgSaved.ContentRevision;

        // 2. Raw editor save detects background update (ProfileVersionConflictException) without mutating Store
        var conflictEx = await Assert.ThrowsAsync<ProfileVersionConflictException>(() =>
            ctrl.SaveRawSubscriptionContentAsync(created.Id, yamlDraft, expectedConfigHash: editorOpenedHash));
        Assert.Equal(created.Id, conflictEx.ProfileId);
        var afterConflict = ctrl.Store.GetSubscription(created.Id, includeRaw: true)!;
        Assert.Equal("Bg-Node", Assert.Single(afterConflict.Nodes).Name);
        Assert.Equal(revAfterBg, afterConflict.ContentRevision);
        Assert.Equal(bgSaved.ConfigHash, afterConflict.ConfigHash);
        Assert.Empty(ctrl.Transactions.ListPending());

        // Retrying with refreshed ConfigHash applies draft cleanly in single lifecycle entry
        var overwritten = await ctrl.SaveRawSubscriptionContentAsync(created.Id, yamlDraft, expectedConfigHash: bgSaved.ConfigHash);
        Assert.Equal("Draft-Node", Assert.Single(overwritten.Nodes).Name);
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
        Assert.False(ctrl.HasUnappliedChanges);
        Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);

        // 3. Custom node save-first preserves saved node as SavedNotApplied when runtime apply fails
        allowReload = false;
        var savedNode = await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
        {
            Id = "custom-save-first",
            Enabled = true,
            Node = new ProxyNode { Name = "Custom-Safe", Type = "socks5", Server = "127.0.0.1", Port = 1089 }
        });

        Assert.Equal("Custom-Safe", savedNode.Node.Name);
        Assert.NotNull(ctrl.Store.GetCustomNode(savedNode.Id));
        Assert.NotNull(new AppStore(ctrlDir).GetCustomNode(savedNode.Id));
        Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConfigApplyState);
        Assert.True(ctrl.HasUnappliedChanges);
        Assert.True(ctrl.DesiredConfigVersion > ctrl.AppliedConfigVersion);
        Assert.Equal(0, ctrl.Runtime.ReentrancyViolationCount);

        // Once runtime apply recovers, RetryApplyPendingConfigAsync brings state back to Synced
        allowReload = true;
        await ctrl.RetryApplyPendingConfigAsync();
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);
        Assert.False(ctrl.HasUnappliedChanges);
        Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
    }

    private sealed record ExpectedAtomicStoreState(
        long StoreEpoch,
        long CustomNodesVersion,
        string? EnabledCustomNodeName,
        long LocalRulesRevision,
        string LocalRuleDomain,
        bool CrsEnabled,
        long CrsContentRevision,
        string CrsTarget,
        string CrsRuleLine,
        long SettingsRevision,
        int MixedPort,
        long SelectionRevision,
        string SelectedNode,
        long SubContentRevision,
        string SubNodeName);

    [Fact]
    public async Task AppStore_AtomicSnapshots_EliminateVersionContentMismatchesAndCrossCollectionTears()
    {
        var dir = Path.Combine(_tempDir, "atomic-snap-concurrency");
        var store = new AppStore(dir);

        // Seed coherent baseline across all collections
        var sub0 = store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-sync", Name = "Sync Sub", Format = "clash",
            Nodes = [new ProxyNode { Name = "SubNode-0", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }],
            Raw = "proxies:\n  - { name: SubNode-0, type: ss, server: 1.1.1.1, port: 8388, cipher: aes-128-gcm, password: pw }\n"
        });
        store.SaveCustomNode(new CustomNodeRecord
        {
            Id = "cn-sync", Enabled = true,
            Node = new ProxyNode { Name = "CN-0", Type = "ss", Server = "2.2.2.2", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }
        });
        store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "lr-sync", Name = "Sync Local", Mode = "structured", MatchType = "domain_suffix",
            Target = "direct", Values = ["lr-0.example.com"], Enabled = true
        });
        var crs0 = store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-sync", Name = "Sync CRS", Url = "https://example.com/crs.txt",
            Target = "direct", Enabled = true, Rules = ["DOMAIN-SUFFIX,crs-0.example.com,DIRECT"]
        });
        store.UpdateSettings(s => s.MixedPort = 10000);
        store.SelectedNode = "sel-0";

        // Part A1: Deterministic BeforeSnapshotLockHookForTest sync-point with interleaved writes + rolled-back failure
        using (var beforePaused = new ManualResetEventSlim(false))
        using (var beforeResume = new ManualResetEventSlim(false))
        {
            store.BeforeSnapshotLockHookForTest = () =>
            {
                beforePaused.Set();
                Assert.True(beforeResume.Wait(5000));
            };
            var readerTask = Task.Run(() => store.CaptureConfigBuildSnapshot());
            Assert.True(beforePaused.Wait(5000));

            // Writer commits multiple mutations + a failed rolled-back write while reader is paused before lock
            store.SaveCustomNode(new CustomNodeRecord
            {
                Id = "cn-sync", Enabled = false,
                Node = new ProxyNode { Name = "CN-Sync-Off", Type = "ss", Server = "2.2.2.2", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }
            });
            store.SaveCustomNode(new CustomNodeRecord
            {
                Id = "cn-sync", Enabled = true,
                Node = new ProxyNode { Name = "CN-Sync-On", Type = "ss", Server = "2.2.2.2", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }
            });
            store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "lr-sync", Name = "Sync Local", Mode = "structured", MatchType = "domain_suffix",
                Target = "direct", Values = ["lr-sync-ok.example.com"], Enabled = true
            });
            store.BeforePersistIndexHookForTest = () => throw new IOException("Injected persist fault");
            try
            {
                Assert.Throws<IOException>(() => store.SaveLocalRule(new LocalRuleRecord
                {
                    Id = "lr-sync", Name = "Sync Local", Mode = "structured", MatchType = "domain_suffix",
                    Target = "reject", Values = ["lr-rolled-back.example.com"], Enabled = true
                }));
            }
            finally { store.BeforePersistIndexHookForTest = null; }

            var expectedStampAfterSync = store.GetStateVersionStamp();
            beforeResume.Set();
            var snap = await readerTask.WaitAsync(TimeSpan.FromSeconds(5));
            store.BeforeSnapshotLockHookForTest = null;

            Assert.Equal(expectedStampAfterSync, snap.Stamp);
            Assert.Equal("CN-Sync-On", Assert.Single(snap.EnabledCustomNodes).Node.Name);
            Assert.Equal(["lr-sync-ok.example.com"], Assert.Single(snap.LocalRules).Values);
            Assert.DoesNotContain(snap.LocalRules, r => r.Values.Contains("lr-rolled-back.example.com"));
        }

        // Part A2: Deterministic InsideSnapshotLockHookForTest proves writer cannot tear an in-lock snapshot
        using (var insidePaused = new ManualResetEventSlim(false))
        using (var insideResume = new ManualResetEventSlim(false))
        {
            store.InsideSnapshotLockHookForTest = () =>
            {
                insidePaused.Set();
                Assert.True(insideResume.Wait(5000));
            };
            var desiredTask = Task.Run(() => store.CaptureDesiredStateInputs());
            Assert.True(insidePaused.Wait(5000));

            var blockedWriter = Task.Run(() => store.UpdateSettings(s => s.MixedPort = 10055));
            Assert.NotSame(blockedWriter, await Task.WhenAny(blockedWriter, Task.Delay(50))); // Writer blocks until lock releases

            insideResume.Set();
            var desiredSnap = await desiredTask.WaitAsync(TimeSpan.FromSeconds(5));
            await blockedWriter.WaitAsync(TimeSpan.FromSeconds(5));
            store.InsideSnapshotLockHookForTest = null;

            Assert.Equal(10000, desiredSnap.Settings.MixedPort);
            Assert.Equal(10055, store.GetSettings().MixedPort);
        }

        // Part B: Continuous multi-thread concurrency stress (>= 36 rapid interleaved writes + injected rollbacks)
        var curStamp = store.GetStateVersionStamp();
        var curState = new ExpectedAtomicStoreState(
            curStamp.StoreEpoch,
            curStamp.CustomNodesVersion,
            "CN-Sync-On",
            store.LocalRulesRevision,
            "lr-sync-ok.example.com",
            true,
            crs0.ContentRevision,
            "direct",
            "DOMAIN-SUFFIX,crs-0.example.com,DIRECT",
            store.SettingsRevision,
            10055,
            store.SelectionRevision,
            "sel-0",
            sub0.ContentRevision,
            "SubNode-0");

        var curMutVer = curStamp.StoreMutationVersion;
        var expectedByMutVer = new ConcurrentDictionary<long, ExpectedAtomicStoreState>();
        expectedByMutVer[curMutVer] = curState;

        var errors = new ConcurrentQueue<string>();
        var stopReaders = 0;
        var configSnapCount = 0;
        var desiredSnapCount = 0;

        void VerifyDesired(StoreDesiredInputsSnapshot d)
        {
            if (!expectedByMutVer.TryGetValue(d.Stamp.StoreMutationVersion, out var exp))
            {
                errors.Enqueue($"Desired: unknown StoreMutationVersion={d.Stamp.StoreMutationVersion}");
                return;
            }
            if (d.Stamp.StoreEpoch != exp.StoreEpoch ||
                d.Stamp.CustomNodesVersion != exp.CustomNodesVersion ||
                d.HasEnabledCustomNodes != (exp.EnabledCustomNodeName != null) ||
                d.LocalRulesRevision != exp.LocalRulesRevision ||
                d.SettingsRevision != exp.SettingsRevision ||
                d.Settings.MixedPort != exp.MixedPort ||
                d.SelectionRevision != exp.SelectionRevision ||
                d.SelectedNode != exp.SelectedNode ||
                d.ActiveSubMetadata?.ContentRevision != exp.SubContentRevision)
            {
                errors.Enqueue($"Desired mismatch at mut={d.Stamp.StoreMutationVersion}: got port={d.Settings.MixedPort}/sel={d.SelectedNode}/cv={d.Stamp.CustomNodesVersion}/hasCn={d.HasEnabledCustomNodes}/lr={d.LocalRulesRevision}");
                return;
            }
            if (exp.CrsEnabled)
            {
                if (d.EnabledRuleSetStamps.Count != 1 ||
                    d.EnabledRuleSetStamps[0].ContentRevision != exp.CrsContentRevision ||
                    d.EnabledRuleSetStamps[0].Target != exp.CrsTarget)
                    errors.Enqueue($"Desired CRS stamp mismatch at mut={d.Stamp.StoreMutationVersion}");
            }
            else if (d.EnabledRuleSetStamps.Count != 0)
            {
                errors.Enqueue($"Desired expected disabled CRS at mut={d.Stamp.StoreMutationVersion}");
            }
        }

        void VerifyConfig(StoreConfigBuildSnapshot s)
        {
            if (!expectedByMutVer.TryGetValue(s.Stamp.StoreMutationVersion, out var exp))
            {
                errors.Enqueue($"Config: unknown StoreMutationVersion={s.Stamp.StoreMutationVersion}");
                return;
            }
            if (s.Stamp.StoreEpoch != exp.StoreEpoch ||
                s.Stamp.CustomNodesVersion != exp.CustomNodesVersion ||
                s.LocalRulesRevision != exp.LocalRulesRevision ||
                s.SettingsRevision != exp.SettingsRevision ||
                s.Settings.MixedPort != exp.MixedPort ||
                s.SelectionRevision != exp.SelectionRevision ||
                s.SelectedNode != exp.SelectedNode ||
                s.ActiveSub?.ContentRevision != exp.SubContentRevision ||
                s.ActiveSub?.Nodes.FirstOrDefault()?.Name != exp.SubNodeName)
            {
                errors.Enqueue($"Config cross-collection tear at mut={s.Stamp.StoreMutationVersion}");
                return;
            }
            var gotCustomName = s.EnabledCustomNodes.Count == 1 ? s.EnabledCustomNodes[0].Node.Name : null;
            if ((exp.EnabledCustomNodeName == null && s.EnabledCustomNodes.Count != 0) ||
                (exp.EnabledCustomNodeName != null && gotCustomName != exp.EnabledCustomNodeName))
                errors.Enqueue($"Config CustomNodes mismatch at mut={s.Stamp.StoreMutationVersion}: cv={s.Stamp.CustomNodesVersion}, expected={exp.EnabledCustomNodeName}, got={gotCustomName}");

            var gotLocal = s.LocalRules.FirstOrDefault(r => r.Id == "lr-sync")?.Values.FirstOrDefault();
            if (gotLocal != exp.LocalRuleDomain)
                errors.Enqueue($"Config LocalRules mismatch at mut={s.Stamp.StoreMutationVersion}: rev={s.LocalRulesRevision}, expected={exp.LocalRuleDomain}, got={gotLocal}");

            if (exp.CrsEnabled)
            {
                if (s.EnabledRuleSetStamps.Count != 1 || s.EnabledCustomRuleSets.Count != 1 ||
                    s.EnabledRuleSetStamps[0].ContentRevision != exp.CrsContentRevision ||
                    s.EnabledCustomRuleSets[0].ContentRevision != exp.CrsContentRevision ||
                    s.EnabledCustomRuleSets[0].Target != exp.CrsTarget ||
                    s.EnabledCustomRuleSets[0].Rules.FirstOrDefault() != exp.CrsRuleLine)
                    errors.Enqueue($"Config CRS mismatch at mut={s.Stamp.StoreMutationVersion}: expected={exp.CrsRuleLine}, got={s.EnabledCustomRuleSets.FirstOrDefault()?.Rules.FirstOrDefault()}");
            }
            else if (s.EnabledRuleSetStamps.Count != 0 || s.EnabledCustomRuleSets.Count != 0)
            {
                errors.Enqueue($"Config expected disabled CRS at mut={s.Stamp.StoreMutationVersion}");
            }
        }

        using var readersReady = new CountdownEvent(3);
        var readers = new Task[]
        {
            Task.Factory.StartNew(() =>
            {
                readersReady.Signal();
                while (Volatile.Read(ref stopReaders) == 0 || Volatile.Read(ref configSnapCount) < 16)
                {
                    VerifyConfig(store.CaptureConfigBuildSnapshot());
                    Interlocked.Increment(ref configSnapCount);
                    Thread.Yield();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default),
            Task.Factory.StartNew(() =>
            {
                readersReady.Signal();
                while (Volatile.Read(ref stopReaders) == 0 || Volatile.Read(ref configSnapCount) < 16)
                {
                    VerifyConfig(store.CaptureConfigBuildSnapshot());
                    Interlocked.Increment(ref configSnapCount);
                    Thread.Yield();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default),
            Task.Factory.StartNew(() =>
            {
                readersReady.Signal();
                while (Volatile.Read(ref stopReaders) == 0 || Volatile.Read(ref desiredSnapCount) < 16)
                {
                    VerifyDesired(store.CaptureDesiredStateInputs());
                    Interlocked.Increment(ref desiredSnapCount);
                    Thread.Yield();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
        };
        Assert.True(readersReady.Wait(TimeSpan.FromSeconds(10)), "Timed out waiting for concurrent snapshot reader threads to start.");

        // 36 rapid interleaved writes across CustomNodes (enable/disable + rename), LocalRules, CustomRuleSets,
        // Settings, SelectedNode, Subscription content, plus fault-injected save rollbacks
        for (var step = 1; step <= 36; step++)
        {
            switch (step % 6)
            {
                case 0:
                    {
                        var enable = (step / 6) % 2 == 1;
                        var nodeName = $"CN-Step-{step}";
                        var nextState = curState with
                        {
                            CustomNodesVersion = curState.CustomNodesVersion + 1,
                            EnabledCustomNodeName = enable ? nodeName : null
                        };
                        expectedByMutVer[curMutVer + 1] = nextState;
                        store.SaveCustomNode(new CustomNodeRecord
                        {
                            Id = "cn-sync", Enabled = enable,
                            Node = new ProxyNode { Name = nodeName, Type = "ss", Server = "2.2.2.2", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }
                        });
                        curMutVer++;
                        curState = nextState;
                        break;
                    }
                case 1:
                    {
                        var dom = $"lr-step-{step}.example.com";
                        var nextState = curState with
                        {
                            LocalRulesRevision = curState.LocalRulesRevision + 1,
                            LocalRuleDomain = dom
                        };
                        expectedByMutVer[curMutVer + 1] = nextState;
                        store.SaveLocalRule(new LocalRuleRecord
                        {
                            Id = "lr-sync", Name = "Sync Local", Mode = "structured", MatchType = "domain_suffix",
                            Target = "direct", Values = [dom], Enabled = true
                        });
                        curMutVer++;
                        curState = nextState;
                        break;
                    }
                case 2:
                    {
                        var ruleLine = $"DOMAIN-SUFFIX,crs-step-{step}.example.com,DIRECT";
                        var target = (step % 12 == 2) ? "proxy" : "direct";
                        var nextState = curState with
                        {
                            CrsEnabled = true,
                            CrsContentRevision = curState.CrsContentRevision + 1,
                            CrsTarget = target,
                            CrsRuleLine = ruleLine
                        };
                        expectedByMutVer[curMutVer + 1] = nextState;
                        store.SaveCustomRuleSet(new HydratedCustomRuleSet
                        {
                            Id = "crs-sync", Name = "Sync CRS", Url = "https://example.com/crs.txt",
                            Target = target, Enabled = true, Rules = [ruleLine]
                        });
                        curMutVer++;
                        curState = nextState;
                        break;
                    }
                case 3:
                    {
                        var port = 10100 + step;
                        var nextState = curState with
                        {
                            SettingsRevision = curState.SettingsRevision + 1,
                            MixedPort = port
                        };
                        expectedByMutVer[curMutVer + 1] = nextState;
                        store.UpdateSettings(s => s.MixedPort = port);
                        curMutVer++;
                        curState = nextState;
                        break;
                    }
                case 4:
                    {
                        var sel = $"sel-step-{step}";
                        var nextState = curState with
                        {
                            SelectionRevision = curState.SelectionRevision + 1,
                            SelectedNode = sel
                        };
                        expectedByMutVer[curMutVer + 1] = nextState;
                        store.SelectedNode = sel;
                        curMutVer++;
                        curState = nextState;
                        break;
                    }
                default:
                    {
                        // Inject a failed write (rollback) first — must NOT advance version or expose uncommitted data
                        store.BeforePersistIndexHookForTest = () => throw new IOException($"Fault at step {step}");
                        try
                        {
                            if (step % 12 == 5)
                                Assert.Throws<IOException>(() => store.SaveCustomNode(new CustomNodeRecord
                                {
                                    Id = "cn-sync", Enabled = true,
                                    Node = new ProxyNode { Name = $"CN-Ghost-{step}", Type = "ss", Server = "9.9.9.9", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }
                                }));
                            else
                                Assert.Throws<IOException>(() => store.SaveLocalRule(new LocalRuleRecord
                                {
                                    Id = "lr-sync", Name = "Ghost", Mode = "structured", MatchType = "domain_suffix",
                                    Target = "reject", Values = [$"ghost-{step}.example.com"], Enabled = true
                                }));
                        }
                        finally { store.BeforePersistIndexHookForTest = null; }
                        Assert.Equal(curMutVer, store.StoreMutationVersion);

                        // Then commit a real subscription or CRS enabled toggle
                        if (step % 12 == 5)
                        {
                            var subNode = $"SubNode-{step}";
                            var nextState = curState with
                            {
                                SubContentRevision = curState.SubContentRevision + 1,
                                SubNodeName = subNode
                            };
                            expectedByMutVer[curMutVer + 1] = nextState;
                            store.SaveSubscription(new HydratedSubscription
                            {
                                Id = "sub-sync", Name = "Sync Sub", Format = "clash",
                                Nodes = [new ProxyNode { Name = subNode, Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }],
                                Raw = $"proxies:\n  - {{ name: {subNode}, type: ss, server: 1.1.1.1, port: 8388, cipher: aes-128-gcm, password: pw }}\n"
                            });
                            curMutVer++;
                            curState = nextState;
                        }
                        else
                        {
                            var nextEnabled = !curState.CrsEnabled;
                            var nextState = curState with { CrsEnabled = nextEnabled };
                            expectedByMutVer[curMutVer + 1] = nextState;
                            var existingCrs = store.GetCustomRuleSet("crs-sync")!;
                            existingCrs.Enabled = nextEnabled;
                            store.SaveCustomRuleSet(existingCrs);
                            curMutVer++;
                            curState = nextState;
                        }
                        break;
                    }
            }
        }

        Volatile.Write(ref stopReaders, 1);
        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(errors);
        Assert.True(Volatile.Read(ref configSnapCount) > 0);
        Assert.True(Volatile.Read(ref desiredSnapCount) > 0);
        Assert.Equal(0, store.PinnedSnapshotFileCount);
        _output.WriteLine($"Atomic concurrency verified: 36 writes + 6 rolled-back faults, {configSnapCount} config snapshots, {desiredSnapCount} desired snapshots, 0 tears.");
    }

    [Fact]
    public async Task AppStore_CaptureConfigBuildSnapshot_MvccPayloadPinningProtectsConcurrentRetireAndReplace()
    {
        var dir = Path.Combine(_tempDir, "mvcc-payload-pinning");
        var store = new AppStore(dir);

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-pin", Name = "Pin Sub", Format = "clash",
            Nodes = [new ProxyNode { Name = "PinSub-V1", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }],
            Raw = "proxies:\n  - { name: PinSub-V1, type: ss, server: 1.1.1.1, port: 8388, cipher: aes-128-gcm, password: pw }\n"
        });
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-pin", Name = "Pin CRS", Url = "https://example.com/pin.txt",
            Target = "direct", Enabled = true, Rules = ["DOMAIN-SUFFIX,pin-v1.example.com,DIRECT"]
        });

        // Force disk hydration of ActiveSub (bypass memory cache)
        store.TrimMemoryCache();
        Assert.False(store.HasCachedProfile);

        var v1SubDataPath = Assert.Single(Directory.GetFiles(store.ProfilesDirectory, "*.json"));
        var v1CrsPath = Assert.Single(Directory.GetFiles(store.RemoteRulesDirectory, "*.json"));

        // Part A: Pause snapshot between lock release and disk hydration while concurrent saves + prune retire v1 payloads
        using (var paused = new ManualResetEventSlim(false))
        using (var resume = new ManualResetEventSlim(false))
        {
            store.AfterSnapshotLockBeforeHydrateHookForTest = () =>
            {
                paused.Set();
                Assert.True(resume.Wait(5000));
            };

            var snapTask = Task.Run(() => store.CaptureConfigBuildSnapshot());
            Assert.True(paused.Wait(5000));
            Assert.True(store.PinnedSnapshotFileCount >= 2);

            // Advance both rule-set and subscription twice so backup references move to v3 and v1 is retired
            for (var v = 2; v <= 3; v++)
            {
                store.SaveCustomRuleSet(new HydratedCustomRuleSet
                {
                    Id = "crs-pin", Name = "Pin CRS", Url = "https://example.com/pin.txt",
                    Target = "direct", Enabled = true, Rules = [$"DOMAIN-SUFFIX,pin-v{v}.example.com,DIRECT"]
                });
                store.SaveSubscription(new HydratedSubscription
                {
                    Id = "sub-pin", Name = "Pin Sub", Format = "clash",
                    Nodes = [new ProxyNode { Name = $"PinSub-V{v}", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }],
                    Raw = $"proxies:\n  - {{ name: PinSub-V{v}, type: ss, server: 1.1.1.1, port: 8388, cipher: aes-128-gcm, password: pw }}\n"
                });
            }
            store.PruneOrphanPayloads();

            // Pinned v1 files MUST still exist on disk despite retirement + PruneOrphanPayloads
            Assert.True(File.Exists(v1SubDataPath));
            Assert.True(File.Exists(v1CrsPath));

            resume.Set();
            var v1Snap = await snapTask.WaitAsync(TimeSpan.FromSeconds(5));
            store.AfterSnapshotLockBeforeHydrateHookForTest = null;

            Assert.NotNull(v1Snap.ActiveSub);
            Assert.Equal(1, v1Snap.ActiveSub!.ContentRevision);
            Assert.Equal("PinSub-V1", Assert.Single(v1Snap.ActiveSub.Nodes).Name);
            var v1Crs = Assert.Single(v1Snap.EnabledCustomRuleSets);
            Assert.Equal(1, v1Crs.ContentRevision);
            Assert.Equal(["DOMAIN-SUFFIX,pin-v1.example.com,DIRECT"], v1Crs.Rules);
            Assert.Equal(1, Assert.Single(v1Snap.EnabledRuleSetStamps).ContentRevision);
            Assert.Equal(0, store.PinnedSnapshotFileCount);

            // Deferred cleanup removes retired v1 files once unpinned, while latest v3 remains readable
            Assert.False(File.Exists(v1SubDataPath));
            Assert.False(File.Exists(v1CrsPath));
        }

        // Part B: ReplaceSnapshot while another snapshot is paused between lock and hydrate
        store.TrimMemoryCache();
        var epochBeforeReplace = store.StoreEpoch;
        using (var paused = new ManualResetEventSlim(false))
        using (var resume = new ManualResetEventSlim(false))
        {
            store.AfterSnapshotLockBeforeHydrateHookForTest = () =>
            {
                paused.Set();
                Assert.True(resume.Wait(5000));
            };

            var preReplaceTask = Task.Run(() => store.CaptureConfigBuildSnapshot());
            Assert.True(paused.Wait(5000));

            store.ReplaceSnapshot(new BackupData
            {
                ActiveSub = "sub-replaced",
                Selected = AppConstants.SmartGroup,
                Settings = new AppSettings { MixedPort = 18888 },
                Subscriptions =
                [
                    new HydratedSubscription
                    {
                        Id = "sub-replaced", Name = "Replaced", Format = "clash",
                        Nodes = [new ProxyNode { Name = "Replaced-Node", Type = "ss", Server = "8.8.8.8", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }],
                        Raw = "proxies:\n  - { name: Replaced-Node, type: ss, server: 8.8.8.8, port: 8388, cipher: aes-128-gcm, password: pw }\n"
                    }
                ],
                CustomRuleSets =
                [
                    new HydratedCustomRuleSet
                    {
                        Id = "crs-replaced", Name = "Replaced CRS", Url = "https://example.com/rep.txt",
                        Target = "reject", Enabled = true, Rules = ["DOMAIN-SUFFIX,replaced.example.com,REJECT"]
                    }
                ]
            });
            Assert.Equal(epochBeforeReplace + 1, store.StoreEpoch);

            resume.Set();
            var preReplaceSnap = await preReplaceTask.WaitAsync(TimeSpan.FromSeconds(5));
            store.AfterSnapshotLockBeforeHydrateHookForTest = null;

            Assert.Equal(epochBeforeReplace, preReplaceSnap.Stamp.StoreEpoch);
            Assert.Equal("sub-pin", preReplaceSnap.ActiveSub!.Id);
            Assert.Equal("PinSub-V3", Assert.Single(preReplaceSnap.ActiveSub.Nodes).Name);
            Assert.Equal(["DOMAIN-SUFFIX,pin-v3.example.com,DIRECT"], Assert.Single(preReplaceSnap.EnabledCustomRuleSets).Rules);
            Assert.Equal(0, store.PinnedSnapshotFileCount);
        }

        var postReplaceSnap = store.CaptureConfigBuildSnapshot();
        Assert.Equal(epochBeforeReplace + 1, postReplaceSnap.Stamp.StoreEpoch);
        Assert.Equal("sub-replaced", postReplaceSnap.ActiveSub!.Id);
        Assert.Equal("Replaced-Node", Assert.Single(postReplaceSnap.ActiveSub.Nodes).Name);
        Assert.Equal(["DOMAIN-SUFFIX,replaced.example.com,REJECT"], Assert.Single(postReplaceSnap.EnabledCustomRuleSets).Rules);

        // Part C: Exception during hydrate hook must still unpin cleanly
        store.TrimMemoryCache();
        store.AfterSnapshotLockBeforeHydrateHookForTest = () => throw new InvalidOperationException("Simulated hydrate abort");
        try
        {
            Assert.Throws<InvalidOperationException>(() => store.CaptureConfigBuildSnapshot());
        }
        finally { store.AfterSnapshotLockBeforeHydrateHookForTest = null; }
        Assert.Equal(0, store.PinnedSnapshotFileCount);
    }

    [Fact]
    public void AppStore_SingleLockSnapshot_ReducesLockHoldAndKeepsDiskHydrationOutsideLock()
    {
        var dir = Path.Combine(_tempDir, "snap-before-after-perf");
        var store = new AppStore(dir);

        var subNodes = Enumerable.Range(0, 100).Select(i => new ProxyNode
        {
            Name = $"SubNode-{i:D3}", Type = "ss", Server = $"s{i}.example.com", Port = 8388,
            Cipher = "aes-256-gcm", Password = $"pw-{i:D3}"
        }).ToList();
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "perf-sub", Name = "Perf Sub", Format = "clash", Nodes = subNodes, Raw = "proxies: []\n"
        });
        for (var i = 0; i < 50; i++)
            store.SaveCustomNode(new CustomNodeRecord
            {
                Id = $"perf-cn-{i:D2}", Enabled = i % 5 != 0,
                Node = new ProxyNode { Name = $"Custom-{i:D2}", Type = "ss", Server = $"c{i}.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }
            });
        for (var i = 0; i < 60; i++)
            store.SaveLocalRule(new LocalRuleRecord
            {
                Id = $"perf-lr-{i:D2}", Name = $"Rule {i}", Mode = "structured", MatchType = "domain_suffix",
                Target = i % 2 == 0 ? "direct" : "proxy", Values = [$"svc{i}-a.example.com", $"svc{i}-b.example.com"], Enabled = true
            });
        for (var i = 0; i < 5; i++)
            store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = $"perf-crs-{i}", Name = $"CRS {i}", Url = $"https://example.com/crs-{i}.txt",
                Target = "direct", Enabled = true,
                Rules = [.. Enumerable.Range(0, 200).Select(j => $"DOMAIN-SUFFIX,r{i}-{j}.example.com,DIRECT")]
            });

        AppStore.EnableTransactionTimingForTest = true;
        try
        {
            // 1. Prove disk hydration / external work stays strictly OUTSIDE _gate (warmup JIT first)
            _ = store.CaptureConfigBuildSnapshot();
            store.TrimMemoryCache();
            store.AfterSnapshotLockBeforeHydrateHookForTest = () => Thread.Sleep(60);
            double outsideTotalMs;
            StoreConfigBuildSnapshot outsideSnap;
            try
            {
                var t0 = Stopwatch.GetTimestamp();
                outsideSnap = store.CaptureConfigBuildSnapshot();
                outsideTotalMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            }
            finally { store.AfterSnapshotLockBeforeHydrateHookForTest = null; }
            Assert.True(outsideTotalMs >= 50.0, $"Expected total >= 50 ms, got {outsideTotalMs:0.000} ms");
            Assert.True(outsideSnap.LockHoldMs < outsideTotalMs - 25.0,
                $"Expected LockHoldMs ({outsideSnap.LockHoldMs:0.000} ms) << total ({outsideTotalMs:0.000} ms)");

            // 2. Compare legacy multi-lock sequential read vs single-lock CaptureConfigBuildSnapshot (uncached & cached)
            const int warmup = 3, runs = 15;
            double legacyUncachedTotalMs = 0, singleUncachedLockHoldMs = 0, singleUncachedLockWaitMs = 0, singleUncachedTotalMs = 0;
            long legacyUncachedAlloc = 0, singleUncachedAlloc = 0;
            double desiredTotalMs = 0;
            long desiredAlloc = 0;

            void LegacyMultiLockRead()
            {
                var activeId = store.ActiveSubId;
                _ = store.GetSubscription(activeId);
                _ = store.CustomNodesVersion;
                _ = store.ListCustomNodes().Where(static c => c.Enabled).ToList();
                _ = store.LocalRulesRevision;
                _ = store.ListLocalRules();
                _ = store.ListCustomRuleSets().Where(static c => c.Enabled).Select(c => store.GetCustomRuleSet(c.Id)!).ToList();
                _ = store.GetSettings();
                _ = store.SelectedNode;
                _ = store.GetNodeOverride();
            }

            for (var i = 0; i < warmup; i++)
            {
                store.TrimMemoryCache();
                LegacyMultiLockRead();
                store.TrimMemoryCache();
                _ = store.CaptureConfigBuildSnapshot();
                _ = store.CaptureDesiredStateInputs();
            }

            var singleLockHoldSamples = new double[runs];
            var singleTotalSamples = new double[runs];
            for (var i = 0; i < runs; i++)
            {
                store.TrimMemoryCache();
                var a0 = GC.GetAllocatedBytesForCurrentThread();
                var t0 = Stopwatch.GetTimestamp();
                LegacyMultiLockRead();
                legacyUncachedTotalMs += Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                legacyUncachedAlloc += Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - a0);

                store.TrimMemoryCache();
                var a1 = GC.GetAllocatedBytesForCurrentThread();
                var t1 = Stopwatch.GetTimestamp();
                var snap = store.CaptureConfigBuildSnapshot();
                var singleMs = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
                singleUncachedTotalMs += singleMs;
                singleTotalSamples[i] = singleMs;
                singleUncachedAlloc += Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - a1);
                singleUncachedLockHoldMs += snap.LockHoldMs;
                singleLockHoldSamples[i] = snap.LockHoldMs;
                singleUncachedLockWaitMs += snap.LockWaitMs;

                var a2 = GC.GetAllocatedBytesForCurrentThread();
                var t2 = Stopwatch.GetTimestamp();
                var desired = store.CaptureDesiredStateInputs();
                desiredTotalMs += Stopwatch.GetElapsedTime(t2).TotalMilliseconds;
                desiredAlloc += Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - a2);
                Assert.Equal(5, desired.EnabledRuleSetStamps.Count);
            }

            Array.Sort(singleLockHoldSamples);
            Array.Sort(singleTotalSamples);
            var medianSingleLockHoldMs = singleLockHoldSamples[runs / 2];
            var medianSingleTotalMs = singleTotalSamples[runs / 2];

            var avgLegacyMs = legacyUncachedTotalMs / runs;
            var avgSingleLockHoldMs = singleUncachedLockHoldMs / runs;
            var avgSingleLockWaitMs = singleUncachedLockWaitMs / runs;
            var avgSingleTotalMs = singleUncachedTotalMs / runs;
            var avgLegacyKb = (legacyUncachedAlloc / (double)runs) / 1024.0;
            var avgSingleKb = (singleUncachedAlloc / (double)runs) / 1024.0;
            var avgDesiredMs = desiredTotalMs / runs;
            var avgDesiredKb = (desiredAlloc / (double)runs) / 1024.0;

            _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "Before(MultiLock Uncached): Total={0:0.000}ms (all disk reads inside lock), Alloc={1:0.0}KB | " +
                "After(SingleLock Uncached): LockWait={2:0.000}ms, LockHold={3:0.000}ms (P50={8:0.000}ms), Total={4:0.000}ms (P50={9:0.000}ms), Alloc={5:0.0}KB | " +
                "DesiredInputs(ZeroIO): Total={6:0.000}ms, Alloc={7:0.0}KB",
                avgLegacyMs, avgLegacyKb, avgSingleLockWaitMs, avgSingleLockHoldMs, avgSingleTotalMs, avgSingleKb,
                avgDesiredMs, avgDesiredKb, medianSingleLockHoldMs, medianSingleTotalMs));

            // Single-lock hold excludes disk hydration so P50 LockHold < P50 total hydration latency, and DesiredInputs allocates far less
            Assert.True(medianSingleLockHoldMs < medianSingleTotalMs && medianSingleLockHoldMs < 5.0,
                $"Expected P50 single-lock LockHold ({medianSingleLockHoldMs:0.000}ms) < P50 total ({medianSingleTotalMs:0.000}ms) and < 5ms");
            Assert.True(avgDesiredKb < avgSingleKb / 4.0,
                $"Expected CaptureDesiredStateInputs alloc ({avgDesiredKb:0.1}KB) << full snapshot ({avgSingleKb:0.1}KB)");
        }
        finally
        {
            AppStore.EnableTransactionTimingForTest = false;
        }
    }

    [Fact]
    public void BackupData_JsonDeserialization_TracksActiveSubSpecifiedAcrossNullAndOmitted()
    {
        const string explicitNullJson = """
            {"kind":"dart-network-control-backup","schemaVersion":1,"appVersion":"3.1.1","createdAt":"2026-01-01T00:00:00Z","data":{"settings":{},"activeSub":null,"subscriptions":[],"customRuleSets":[],"localRules":[],"customNodes":[]}}
            """;
        var explicitNullDoc = JsonSerializer.Deserialize(explicitNullJson, DartJsonContext.Default.BackupDocument);
        Assert.NotNull(explicitNullDoc);
        Assert.Equal("3.1.1", explicitNullDoc!.AppVersion);
        Assert.Null(explicitNullDoc.Data.ActiveSub);
        Assert.True(explicitNullDoc.Data.ActiveSubSpecified);

        const string explicitValueJson = """
            {"kind":"dart-network-control-backup","schemaVersion":1,"appVersion":"3.2.1","createdAt":"2026-01-01T00:00:00Z","data":{"settings":{},"activeSub":"sub-b","subscriptions":[],"customRuleSets":[],"localRules":[],"customNodes":[]}}
            """;
        var explicitValueDoc = JsonSerializer.Deserialize(explicitValueJson, DartJsonContext.Default.BackupDocument);
        Assert.NotNull(explicitValueDoc);
        Assert.Equal("sub-b", explicitValueDoc!.Data.ActiveSub);
        Assert.True(explicitValueDoc.Data.ActiveSubSpecified);

        const string omittedBothJson = """
            {"kind":"dart-network-control-backup","schemaVersion":1,"createdAt":"2026-01-01T00:00:00Z","data":{"settings":{},"subscriptions":[],"customRuleSets":[],"localRules":[],"customNodes":[]}}
            """;
        var omittedDoc = JsonSerializer.Deserialize(omittedBothJson, DartJsonContext.Default.BackupDocument);
        Assert.NotNull(omittedDoc);
        Assert.Equal("", omittedDoc!.AppVersion);
        Assert.Null(omittedDoc.Data.ActiveSub);
        Assert.False(omittedDoc.Data.ActiveSubSpecified);

        var outDoc = new BackupDocument
        {
            AppVersion = AppConstants.AppVersion,
            CreatedAt = "2026-01-01T00:00:00Z",
            Data = new BackupData { ActiveSub = null }
        };
        foreach (var ctx in new[] { DartJsonContext.Default, DartJsonContext.Compact })
        {
            var json = JsonSerializer.Serialize(outDoc, ctx.BackupDocument);
            using var parsed = JsonDocument.Parse(json);
            var dataEl = parsed.RootElement.GetProperty("data");
            Assert.True(dataEl.TryGetProperty("activeSub", out var activeSubEl));
            Assert.Equal(JsonValueKind.Null, activeSubEl.ValueKind);
        }
    }

    [Fact]
    public void AppStore_DeactivatedSubscription_AuditRepro_PreservesNullAcrossExportRestoreAndReload()
    {
        var dir = Path.Combine(_tempDir, "deactivated-audit-repro");
        var store = new AppStore(dir);
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "demo",
            Name = "Demo",
            Format = "links",
            Nodes = [new ProxyNode { Name = "Demo-01", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }],
            Raw = "ss://demo"
        });
        Assert.Equal("demo", store.ActiveSubId);

        store.CommitProfileActivation(null);
        Assert.Null(store.ActiveSubId);

        var snapshot = store.ExportSnapshot();
        Assert.Null(snapshot.ActiveSub);
        Assert.True(snapshot.ActiveSubSpecified);

        var reloadedAfterDeactivate = new AppStore(dir);
        Assert.Null(reloadedAfterDeactivate.ActiveSubId);

        reloadedAfterDeactivate.CommitProfileActivation("demo");
        Assert.Equal("demo", reloadedAfterDeactivate.ActiveSubId);

        var expectedManifest = BackupManifestVerifier.ComputeExpectedForSnapshot(snapshot);
        reloadedAfterDeactivate.ReplaceSnapshot(snapshot);
        Assert.Null(reloadedAfterDeactivate.ActiveSubId);
        var diskSnap = BackupManifestVerifier.ComputeFromStore(reloadedAfterDeactivate);
        Assert.True(diskSnap.PayloadFilesHealthy);
        Assert.Equal(expectedManifest, diskSnap.Manifest);

        var reloadedAfterRestore = new AppStore(dir);
        Assert.Null(reloadedAfterRestore.ActiveSubId);

        // RepairIndex: dangling ID repairs to first subscription, whereas whitespace repairs to null
        var rawConfig = File.ReadAllText(reloadedAfterRestore.ConfigPath);
        using (var doc = JsonDocument.Parse(rawConfig))
        {
            Assert.False(doc.RootElement.TryGetProperty("activeSub", out _));
        }

        var idxWithDangling = JsonSerializer.Deserialize(rawConfig, DartJsonContext.Default.AppStoreIndex)!;
        idxWithDangling.ActiveSub = "missing-demo";
        File.WriteAllText(reloadedAfterRestore.ConfigPath, JsonSerializer.Serialize(idxWithDangling, DartJsonContext.Default.AppStoreIndex));
        var repairedDangling = new AppStore(dir);
        Assert.Equal("demo", repairedDangling.ActiveSubId);

        var idxWithBlank = JsonSerializer.Deserialize(File.ReadAllText(reloadedAfterRestore.ConfigPath), DartJsonContext.Default.AppStoreIndex)!;
        idxWithBlank.ActiveSub = "   ";
        File.WriteAllText(reloadedAfterRestore.ConfigPath, JsonSerializer.Serialize(idxWithBlank, DartJsonContext.Default.AppStoreIndex));
        var repairedBlank = new AppStore(dir);
        Assert.Null(repairedBlank.ActiveSubId);
    }

    [Fact]
    public void BackupActiveSubResolution_CoversAllFiveSemanticCasesAndLegacyVersionCompatibility()
    {
        static HydratedSubscription MakeSub(string id, string name, int port) => new()
        {
            Id = id,
            Name = name,
            Format = "links",
            Nodes = [new ProxyNode { Name = $"{name}-01", Type = "ss", Server = "1.1.1.1", Port = port, Cipher = "aes-128-gcm", Password = "pw" }],
            Raw = $"ss://{id}"
        };

        static CustomNodeRecord MakeLocalNode(string id, string name, int port) => new()
        {
            Id = id,
            Enabled = true,
            Node = new ProxyNode { Name = name, Type = "ss", Server = "2.2.2.2", Port = port, Cipher = "aes-128-gcm", Password = "pw" }
        };

        static string BuildRawBackupJson(string? appVersion, bool includeActiveSub, string? activeSubValue, List<HydratedSubscription> subs)
        {
            var probeJson = JsonSerializer.Serialize(
                new BackupDocument { Data = new BackupData { Subscriptions = subs } },
                DartJsonContext.Compact.BackupDocument);
            using var probeDoc = JsonDocument.Parse(probeJson);
            var subsJson = probeDoc.RootElement.GetProperty("data").GetProperty("subscriptions").GetRawText();
            var versionPart = appVersion == null ? "" : $"\"appVersion\":{JsonSerializer.Serialize(appVersion, DartJsonContext.Compact.String)},";
            var activePart = !includeActiveSub ? "" : $"\"activeSub\":{(activeSubValue == null ? "null" : JsonSerializer.Serialize(activeSubValue, DartJsonContext.Compact.String))},";
            return "{\"kind\":\"dart-network-control-backup\",\"schemaVersion\":1," + versionPart
                + "\"createdAt\":\"2026-01-01T00:00:00Z\",\"data\":{\"settings\":{}," + activePart
                + "\"subscriptions\":" + subsJson
                + ",\"customRuleSets\":[],\"localRules\":[],\"customNodes\":[]}}";
        }

        // 0. Direct ResolveRestoredActiveSubId semantics
        var sampleSubs = new List<HydratedSubscription> { MakeSub("sub-a", "Alpha", 8381), MakeSub("sub-b", "Beta", 8382) };
        Assert.Null(AppStore.ResolveRestoredActiveSubId(null, sampleSubs, static s => s.Id));
        Assert.Null(AppStore.ResolveRestoredActiveSubId("", sampleSubs, static s => s.Id));
        Assert.Null(AppStore.ResolveRestoredActiveSubId("   ", sampleSubs, static s => s.Id));
        Assert.Equal("sub-b", AppStore.ResolveRestoredActiveSubId("sub-b", sampleSubs, static s => s.Id));
        Assert.Equal("sub-a", AppStore.ResolveRestoredActiveSubId("missing-id", sampleSubs, static s => s.Id));
        Assert.Equal("sub-a", AppStore.ResolveRestoredActiveSubId(null, sampleSubs, static s => s.Id, legacyMissingActiveSubFallback: true));
        Assert.Null(AppStore.ResolveRestoredActiveSubId("missing-id", Array.Empty<HydratedSubscription>(), static s => s.Id));
        Assert.Null(AppStore.ResolveRestoredActiveSubId(null, Array.Empty<HydratedSubscription>(), static s => s.Id, legacyMissingActiveSubFallback: true));

        var explicitNullSnap = new BackupData { Subscriptions = sampleSubs, ActiveSub = null };
        var unspecifiedSnap = new BackupData { Subscriptions = sampleSubs };
        Assert.True(explicitNullSnap.ActiveSubSpecified);
        Assert.False(unspecifiedSnap.ActiveSubSpecified);
        Assert.Null(AppStore.ResolveRestoredActiveSubId(explicitNullSnap, legacyMissingActiveSubFallback: true));
        Assert.Equal("sub-a", AppStore.ResolveRestoredActiveSubId(unspecifiedSnap, legacyMissingActiveSubFallback: true));
        Assert.Null(AppStore.ResolveRestoredActiveSubId(unspecifiedSnap, legacyMissingActiveSubFallback: false));

        // 1. Multiple subscriptions + deactivated (null) WITH local nodes AND WITHOUT local nodes
        foreach (var withLocalNodes in new[] { false, true })
        {
            var caseDir = Path.Combine(_tempDir, withLocalNodes ? "case-deact-with-local" : "case-deact-no-local");
            var store = new AppStore(caseDir);
            var backups = new BackupService(store, new ProfileHistoryStore(caseDir));
            store.SaveSubscription(MakeSub("sub-a", "Alpha", 8381));
            store.SaveSubscription(MakeSub("sub-b", "Beta", 8382));
            if (withLocalNodes) store.SaveCustomNode(MakeLocalNode("cn-1", "Local-A", 9001));
            store.CommitProfileActivation(null);
            Assert.Null(store.ActiveSubId);

            var backupPath = Path.Combine(caseDir, "deactivated.json");
            backups.ExportBackup(backupPath);
            using (var exportedJson = JsonDocument.Parse(File.ReadAllText(backupPath)))
            {
                var dataEl = exportedJson.RootElement.GetProperty("data");
                Assert.True(dataEl.TryGetProperty("activeSub", out var activeEl));
                Assert.Equal(JsonValueKind.Null, activeEl.ValueKind);
            }

            // Mutate live state before restore to prove restore actually clears ActiveSubId
            store.CommitProfileActivation("sub-a");
            Assert.Equal("sub-a", store.ActiveSubId);

            var (loadedDoc, _) = BackupService.LoadAndValidateBackup(backupPath);
            Assert.Null(loadedDoc.Data.ActiveSub);
            var expectedManifest = BackupManifestVerifier.ComputeExpectedForSnapshot(loadedDoc.Data);

            var summary = backups.SelectBackupFile(backupPath);
            backups.RestoreSelectedBackup(summary.Token);
            Assert.Null(store.ActiveSubId);
            Assert.Equal(withLocalNodes ? 1 : 0, store.ListCustomNodes().Count);

            var actualSnap = BackupManifestVerifier.ComputeFromStore(store);
            Assert.True(actualSnap.PayloadFilesHealthy);
            Assert.Equal(expectedManifest, actualSnap.Manifest);

            var reloaded = new AppStore(caseDir);
            Assert.Null(reloaded.ActiveSubId);
        }

        // 2. Valid ActiveSub ("sub-b")
        {
            var caseDir = Path.Combine(_tempDir, "case-valid-sub-b");
            var store = new AppStore(caseDir);
            var backups = new BackupService(store, new ProfileHistoryStore(caseDir));
            store.SaveSubscription(MakeSub("sub-a", "Alpha", 8381));
            store.SaveSubscription(MakeSub("sub-b", "Beta", 8382));
            store.CommitProfileActivation("sub-b");

            var backupPath = Path.Combine(caseDir, "valid-sub-b.json");
            backups.ExportBackup(backupPath);
            store.CommitProfileActivation("sub-a");

            var (loadedDoc, _) = BackupService.LoadAndValidateBackup(backupPath);
            Assert.Equal("sub-b", loadedDoc.Data.ActiveSub);
            var expectedManifest = BackupManifestVerifier.ComputeExpectedForSnapshot(loadedDoc.Data);

            var summary = backups.SelectBackupFile(backupPath);
            backups.RestoreSelectedBackup(summary.Token);
            Assert.Equal("sub-b", store.ActiveSubId);
            var actualSnap = BackupManifestVerifier.ComputeFromStore(store);
            Assert.True(actualSnap.PayloadFilesHealthy);
            Assert.Equal(expectedManifest, actualSnap.Manifest);
            Assert.Equal("sub-b", new AppStore(caseDir).ActiveSubId);
        }

        // 3. Non-existent ActiveSub ("missing-id") -> consistent fallback to first subscription across all components
        {
            var caseDir = Path.Combine(_tempDir, "case-dangling-active");
            var store = new AppStore(caseDir);
            var backups = new BackupService(store, new ProfileHistoryStore(caseDir));
            var rawSnap = new BackupData
            {
                ActiveSub = "missing-id",
                Subscriptions = [MakeSub("sub-a", "Alpha", 8381), MakeSub("sub-b", "Beta", 8382)]
            };
            var rawExpectedManifest = BackupManifestVerifier.ComputeExpectedForSnapshot(rawSnap);

            var backupPath = Path.Combine(caseDir, "dangling.json");
            File.WriteAllText(backupPath, BuildRawBackupJson("3.2.1", includeActiveSub: true, "missing-id", rawSnap.Subscriptions));
            var (loadedDoc, _) = BackupService.LoadAndValidateBackup(backupPath);
            Assert.Equal("sub-a", loadedDoc.Data.ActiveSub);
            Assert.Equal(rawExpectedManifest, BackupManifestVerifier.ComputeExpectedForSnapshot(loadedDoc.Data));

            // Direct ReplaceSnapshot with dangling snapshot agrees with BackupService restore
            store.ReplaceSnapshot(rawSnap);
            Assert.Equal("sub-a", store.ActiveSubId);
            Assert.Equal(rawExpectedManifest, BackupManifestVerifier.ComputeFromStore(store).Manifest);

            store.CommitProfileActivation("sub-b");
            var summary = backups.SelectBackupFile(backupPath);
            backups.RestoreSelectedBackup(summary.Token);
            Assert.Equal("sub-a", store.ActiveSubId);
            var actualSnap = BackupManifestVerifier.ComputeFromStore(store);
            Assert.True(actualSnap.PayloadFilesHealthy);
            Assert.Equal(rawExpectedManifest, actualSnap.Manifest);
            Assert.Equal("sub-a", new AppStore(caseDir).ActiveSubId);
        }

        // 4. Zero subscriptions ([]) -> null regardless of ActiveSub or legacy version
        {
            var caseDir = Path.Combine(_tempDir, "case-zero-subs");
            var store = new AppStore(caseDir);
            var backups = new BackupService(store, new ProfileHistoryStore(caseDir));
            store.SaveSubscription(MakeSub("sub-existing", "Existing", 8381));

            foreach (var (name, json) in new[]
            {
                ("zero-dangling", BuildRawBackupJson("3.2.1", includeActiveSub: true, "missing-id", [])),
                ("zero-legacy-omitted", BuildRawBackupJson("3.1.1", includeActiveSub: false, null, []))
            })
            {
                var backupPath = Path.Combine(caseDir, $"{name}.json");
                File.WriteAllText(backupPath, json);
                var (loadedDoc, _) = BackupService.LoadAndValidateBackup(backupPath);
                Assert.Null(loadedDoc.Data.ActiveSub);
                var expectedManifest = BackupManifestVerifier.ComputeExpectedForSnapshot(loadedDoc.Data);

                var summary = backups.SelectBackupFile(backupPath);
                backups.RestoreSelectedBackup(summary.Token);
                Assert.Null(store.ActiveSubId);
                Assert.Empty(store.ListSubscriptions());
                var actualSnap = BackupManifestVerifier.ComputeFromStore(store);
                Assert.True(actualSnap.PayloadFilesHealthy);
                Assert.Equal(expectedManifest, actualSnap.Manifest);
                Assert.Null(new AppStore(caseDir).ActiveSubId);
            }
        }

        // 5. Version-gated missing ActiveSub: unpatched 3.2.1 vs legacy < 3.2.1 (explicit & omitted appVersion) vs legacy explicit null
        var versionCases = new (string Name, string? AppVersion, bool IncludeActiveSub, string? ActiveSubVal, string? ExpectedActive)[]
        {
            ("unpatched-321-omitted", "3.2.1", false, null, null),
            ("legacy-311-omitted", "3.1.1", false, null, "sub-a"),
            ("legacy-no-version-omitted", null, false, null, "sub-a"),
            ("legacy-311-explicit-null", "3.1.1", true, null, null)
        };
        foreach (var (name, appVersion, includeActiveSub, activeSubVal, expectedActive) in versionCases)
        {
            var caseDir = Path.Combine(_tempDir, $"case-{name}");
            var store = new AppStore(caseDir);
            var backups = new BackupService(store, new ProfileHistoryStore(caseDir));
            // Pre-populate store with sub-b active so any failure to update ActiveSub is caught
            store.SaveSubscription(MakeSub("sub-a", "Alpha", 8381));
            store.SaveSubscription(MakeSub("sub-b", "Beta", 8382));
            store.CommitProfileActivation("sub-b");

            var backupPath = Path.Combine(caseDir, $"{name}.json");
            var subs = new List<HydratedSubscription> { MakeSub("sub-a", "Alpha", 8381), MakeSub("sub-b", "Beta", 8382) };
            File.WriteAllText(backupPath, BuildRawBackupJson(appVersion, includeActiveSub, activeSubVal, subs));

            var (loadedDoc, _) = BackupService.LoadAndValidateBackup(backupPath);
            Assert.Equal(appVersion ?? "", loadedDoc.AppVersion);
            Assert.Equal(expectedActive, loadedDoc.Data.ActiveSub);
            var expectedManifest = BackupManifestVerifier.ComputeExpectedForSnapshot(loadedDoc.Data);

            var summary = backups.SelectBackupFile(backupPath);
            backups.RestoreSelectedBackup(summary.Token);
            Assert.Equal(expectedActive, store.ActiveSubId);

            var actualSnap = BackupManifestVerifier.ComputeFromStore(store);
            Assert.True(actualSnap.PayloadFilesHealthy);
            Assert.Equal(expectedManifest, actualSnap.Manifest);
            Assert.Equal(expectedActive, new AppStore(caseDir).ActiveSubId);
        }
    }

    [Fact]
    public void AppStore_TryGetCachedSubscriptionRuleCount_AvoidsDiskOnMissAndCloningOnHit()
    {
        var caseDir = Path.Combine(_tempDir, "cached-rule-count");
        var store = new AppStore(caseDir);

        Assert.False(store.TryGetCachedSubscriptionRuleCount(null, out var nullCount));
        Assert.Equal(0, nullCount);
        Assert.False(store.TryGetCachedSubscriptionRuleCount("   ", out var blankCount));
        Assert.Equal(0, blankCount);
        Assert.False(store.TryGetCachedSubscriptionRuleCount("missing-id", out var missingCount));
        Assert.Equal(0, missingCount);

        var rules = Enumerable.Range(0, 500)
            .Select(static i => $"DOMAIN-SUFFIX,rule{i:D4}.example.com,PROXY")
            .ToList();
        var nodes = Enumerable.Range(0, 50)
            .Select(static i => new ProxyNode
            {
                Name = $"Node-{i:D2}",
                Type = "ss",
                Server = $"s{i}.example.com",
                Port = 8388,
                Cipher = "aes-256-gcm",
                Password = $"pw-{i}"
            })
            .ToList();

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-count-test",
            Name = "Large Profile",
            Format = "clash",
            Nodes = nodes,
            ClashRules = rules
        });

        // Cache hit: exact count, zero cloning
        Assert.True(store.HasCachedProfile);
        Assert.True(store.TryGetCachedSubscriptionRuleCount("sub-count-test", out var warmCount));
        Assert.Equal(500, warmCount);

        var alloc0 = GC.GetAllocatedBytesForCurrentThread();
        var hit = store.TryGetCachedSubscriptionRuleCount("sub-count-test", out var warmCount2);
        var cachedReadAlloc = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - alloc0);

        var cloneAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        var cloned = store.GetSubscription("sub-count-test");
        var cloneAlloc = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - cloneAlloc0);

        Assert.True(hit);
        Assert.Equal(500, warmCount2);
        Assert.NotNull(cloned);
        Assert.Equal(500, cloned!.ClashRules.Count);
        Assert.True(cachedReadAlloc < 256, $"Expected zero/near-zero allocation on cached count read, got {cachedReadAlloc}B.");
        Assert.True(cloneAlloc > 10_000, $"Expected GetSubscription clone to allocate >10KB, got {cloneAlloc}B.");

        // Cache miss after TrimMemoryCache: does not read disk or repopulate cache
        store.TrimMemoryCache();
        Assert.False(store.HasCachedProfile);
        Assert.False(store.TryGetCachedSubscriptionRuleCount("sub-count-test", out var missCount));
        Assert.Equal(0, missCount);
        Assert.False(store.HasCachedProfile);

        // Fresh store instance with cold cache also returns false without reading disk
        var freshStore = new AppStore(caseDir);
        Assert.False(freshStore.HasCachedProfile);
        Assert.False(freshStore.TryGetCachedSubscriptionRuleCount("sub-count-test", out var coldCount));
        Assert.Equal(0, coldCount);
        Assert.False(freshStore.HasCachedProfile);

        // Hydrating populates cache; metadata update and removal invalidate it
        Assert.NotNull(store.GetSubscription("sub-count-test"));
        Assert.True(store.TryGetCachedSubscriptionRuleCount("sub-count-test", out var rewarmedCount));
        Assert.Equal(500, rewarmedCount);

        Assert.True(store.TryUpdateSubscriptionMetadata("sub-count-test", static e => e.Name = "Renamed"));
        Assert.False(store.TryGetCachedSubscriptionRuleCount("sub-count-test", out var afterMetaCount));
        Assert.Equal(0, afterMetaCount);

        Assert.NotNull(store.GetSubscription("sub-count-test"));
        Assert.True(store.RemoveSubscription("sub-count-test"));
        Assert.False(store.TryGetCachedSubscriptionRuleCount("sub-count-test", out var afterRemoveCount));
        Assert.Equal(0, afterRemoveCount);
    }

    [Fact]
    public void AppStore_GetCustomRuleSetPreviewRules_CapsAtMaxLinesInOrderAndSkipsUnneededFiles()
    {
        var caseDir = Path.Combine(_tempDir, "crs-preview");
        var store = new AppStore(caseDir);

        static List<string> MakeRules(string prefix, int count) =>
            Enumerable.Range(0, count).Select(i => $"DOMAIN-SUFFIX,{prefix}-{i:D4}.example.com,PROXY").ToList();

        var crs1Rules = MakeRules("s1", 30);
        crs1Rules.Insert(10, "   ");
        crs1Rules.Insert(20, "");
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-1", Name = "Set 1", Url = "https://rules.example/1.list", Target = "proxy", Enabled = true,
            Rules = crs1Rules
        });
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-disabled", Name = "Disabled Set", Url = "https://rules.example/dis.list", Target = "direct", Enabled = false,
            Rules = MakeRules("dis", 25)
        });
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-2", Name = "Set 2", Url = "https://rules.example/2.list", Target = "proxy", Enabled = true,
            Rules = MakeRules("s2", 40)
        });
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-3", Name = "Set 3", Url = "https://rules.example/3.list", Target = "proxy", Enabled = true,
            Rules = MakeRules("s3", 35)
        });
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-4-huge", Name = "Huge Set 4", Url = "https://rules.example/4.list", Target = "proxy", Enabled = true,
            Rules = MakeRules("s4", 10_000)
        });

        Assert.Empty(store.GetCustomRuleSetPreviewRules(0));
        Assert.Empty(store.GetCustomRuleSetPreviewRules(-10));

        // Exact 80-line order matching full per-set hydration of enabled custom rule sets
        var preview80 = store.GetCustomRuleSetPreviewRules(80, enabledOnly: true);
        var expected80 = store.ListCustomRuleSets()
            .Where(static c => c.Enabled)
            .Select(c => store.GetCustomRuleSet(c.Id)!)
            .SelectMany(static c => c.Rules)
            .Where(static r => !string.IsNullOrWhiteSpace(r))
            .Take(80)
            .ToList();
        Assert.Equal(80, preview80.Count);
        Assert.Equal(expected80, preview80);
        Assert.Equal("DOMAIN-SUFFIX,s1-0000.example.com,PROXY", preview80[0]);
        Assert.Equal("DOMAIN-SUFFIX,s1-0029.example.com,PROXY", preview80[29]);
        Assert.Equal("DOMAIN-SUFFIX,s2-0000.example.com,PROXY", preview80[30]);
        Assert.Equal("DOMAIN-SUFFIX,s2-0039.example.com,PROXY", preview80[69]);
        Assert.Equal("DOMAIN-SUFFIX,s3-0000.example.com,PROXY", preview80[70]);
        Assert.Equal("DOMAIN-SUFFIX,s3-0009.example.com,PROXY", preview80[79]);
        Assert.Equal(0, store.PinnedSnapshotFileCount);

        // Prove crs-4-huge (10,000 rules) is skipped by comparing allocations against full hydration
        _ = store.GetCustomRuleSetPreviewRules(80, enabledOnly: true);
        var pAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        var previewCheck = store.GetCustomRuleSetPreviewRules(80, enabledOnly: true);
        var previewAlloc = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - pAlloc0);

        var fAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        var fullHydrated = store.ListCustomRuleSets()
            .Where(static c => c.Enabled)
            .Select(c => store.GetCustomRuleSet(c.Id)!)
            .ToList();
        var fullAlloc = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - fAlloc0);

        Assert.Equal(80, previewCheck.Count);
        Assert.Equal(4, fullHydrated.Count);
        Assert.True(previewAlloc < fullAlloc / 5,
            $"Expected capped preview alloc ({previewAlloc:N0}B) to be << full hydration ({fullAlloc:N0}B).");

        // enabledOnly: false includes disabled set in exact order
        var previewAll = store.GetCustomRuleSetPreviewRules(80, enabledOnly: false);
        Assert.Equal(80, previewAll.Count);
        Assert.Equal("DOMAIN-SUFFIX,dis-0000.example.com,PROXY", previewAll[30]);
        Assert.Equal("DOMAIN-SUFFIX,dis-0024.example.com,PROXY", previewAll[54]);
        Assert.Equal("DOMAIN-SUFFIX,s2-0000.example.com,PROXY", previewAll[55]);

        // Pre-cancelled token cancels cleanly and unpins all snapshot files
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => store.GetCustomRuleSetPreviewRules(80, enabledOnly: true, cts.Token));
        Assert.Equal(0, store.PinnedSnapshotFileCount);
    }

    [Fact]
    public void SecretMaterialVersion_UnrelatedStoreWrites_DoNotIncrementOrRebuildSecretMatcher()
    {
        var dir = Path.Combine(_tempDir, "secret-ver-unrelated");
        var store = new AppStore(dir);
        var sub = store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-main",
            Name = "Main Profile",
            Url = "https://sub.example.com/api/subSecretPathToken01?token=subTok01",
            Format = "clash",
            Nodes =
            [
                new ProxyNode
                {
                    Name = "HK-01", Type = "trojan", Server = "hk01.secret.example",
                    Port = 443, Password = "trojanPassSecret01"
                }
            ]
        }, makeActiveIfNone: true);
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-1",
            Name = "Corp Rules",
            Url = "https://rules.example.com/crsSecretToken01/list.yaml",
            Target = "direct",
            Enabled = true,
            Rules = ["DOMAIN-SUFFIX,corp.example,DIRECT"]
        });

        using var core = new CoreManager(store);
        using var api = new ClashApiClient();
        var toolbox = new ToolboxService(store, core, api, () => Task.FromResult((sub, new BuiltCoreConfig())));

        const string sample = "node=hk01.secret.example pwd=trojanPassSecret01 crs=crsSecretToken01";
        var initialRedacted = toolbox.RedactForExport(sample);
        Assert.DoesNotContain("trojanPassSecret01", initialRedacted);
        Assert.DoesNotContain("crsSecretToken01", initialRedacted);
        Assert.Equal(1, toolbox.SecretMatcherBuildCountForTest);

        var secretVer0 = store.SecretMaterialVersion;
        var mutVer0 = store.StoreMutationVersion;

        // Routine store writes that MUST NOT increment SecretMaterialVersion or rebuild SecretMatcher
        store.SelectedNode = "HK-01";
        store.LastRunning = true;
        store.CommitRoutingSelection("HK-01", new ManagedNodeOverride
        {
            ProfileId = "sub-main", Group = AppConstants.ProxyGroup, Name = "HK-01"
        }, updateOverride: true);
        store.SetGeoTimestamps(updatedAt: 1_700_000_111_000L, attemptedAt: 1_700_000_222_000L);
        Assert.True(store.TryBeginSubscriptionRefresh("sub-main", 1_700_000_333_000L, out _));

        // Local rules (Save, ApplyQuick, Remove)
        var lr = store.SaveLocalRule(new LocalRuleRecord
        {
            Id = "lr-1", Name = "Local Direct", Mode = "structured",
            MatchType = "domain_suffix", Target = "direct", Values = ["intranet.local"], Enabled = true
        });
        _ = store.ApplyQuickLocalRule("domain_suffix", "quick.local", "reject");
        Assert.True(store.RemoveLocalRule(lr.Id));

        // Non-YAML UpdateSettings
        store.UpdateSettings(s =>
        {
            s.MixedPort = 7895;
            s.Theme = "dark";
            s.LogLevel = "debug";
        });

        // Non-URL subscription & custom rule-set metadata updates (including whitespace-only URL)
        Assert.True(store.TryUpdateSubscriptionMetadata("sub-main", e =>
        {
            e.Name = "Main Profile Renamed";
            e.AutoUpdateMinutes = 120;
            e.Url = "  https://sub.example.com/api/subSecretPathToken01?token=subTok01  ";
        }));
        var crsEdit = store.GetCustomRuleSet("crs-1")!;
        crsEdit.Name = "Corp Rules Renamed";
        crsEdit.Target = "proxy";
        crsEdit.Enabled = false;
        crsEdit.Url = "  https://rules.example.com/crsSecretToken01/list.yaml  ";
        store.SaveCustomRuleSet(crsEdit);

        // Regression check: StoreMutationVersion advanced, SecretMaterialVersion did NOT, and zero SecretMatcher rebuilds occurred
        Assert.True(store.StoreMutationVersion >= mutVer0 + 11);
        Assert.Equal(secretVer0, store.SecretMaterialVersion);
        Assert.Equal(initialRedacted, toolbox.RedactForExport(sample));
        Assert.Equal(1, toolbox.SecretMatcherBuildCountForTest);
    }

    [Fact]
    public void SecretMaterialVersion_SecretBearingCommits_IncrementAndImmediatelyRedactNewSecrets()
    {
        var dir = Path.Combine(_tempDir, "secret-ver-bearing");
        var store = new AppStore(dir);
        using var core = new CoreManager(store);
        using var api = new ClashApiClient();
        var toolbox = new ToolboxService(store, core, api, () => Task.FromResult((new HydratedSubscription(), new BuiltCoreConfig())));

        // Initial warm
        _ = toolbox.RedactForExport("warmup line");
        Assert.Equal(1, toolbox.SecretMatcherBuildCountForTest);

        long prevSecretVer = store.SecretMaterialVersion;
        int prevBuilds = toolbox.SecretMatcherBuildCountForTest;

        void AssertIncrementedAndRedacted(string secretValue)
        {
            Assert.True(store.SecretMaterialVersion > prevSecretVer,
                $"Expected SecretMaterialVersion > {prevSecretVer} after secret-bearing commit.");
            var text = $"leaked value={secretValue} end";
            var redacted = toolbox.RedactForExport(text);
            Assert.DoesNotContain(secretValue, redacted);
            var freshRedacted = new ToolboxService(store, core, api, () => Task.FromResult((new HydratedSubscription(), new BuiltCoreConfig()))).RedactForExport(text);
            Assert.Equal(freshRedacted, redacted);
            Assert.Equal(prevBuilds + 1, toolbox.SecretMatcherBuildCountForTest);
            prevSecretVer = store.SecretMaterialVersion;
            prevBuilds = toolbox.SecretMatcherBuildCountForTest;
        }

        // 1. SaveSubscription
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-1", Name = "Sub 1", Url = "https://a.example/saveSubSecretTok01", Format = "clash",
            Nodes = [new ProxyNode { Name = "N1", Type = "trojan", Server = "s1.example", Port = 443, Password = "saveSubNodePass01" }],
            Raw = "proxies:\n  - { name: N1, type: trojan, server: s1.example, port: 443, password: saveSubNodePass01 }\n"
        }, makeActiveIfNone: true);
        AssertIncrementedAndRedacted("saveSubNodePass01");

        // 2. TryCommitSubscriptionRefresh
        Assert.True(store.TryBeginSubscriptionRefresh("sub-1", 1_700_000_001_000L, out var ticket));
        const string refreshedRaw = "proxies:\n  - { name: N1, type: trojan, server: s1.example, port: 443, password: refreshedSubPass02 }\n";
        var parsed = SubscriptionService.ParseContent(refreshedRaw);
        Assert.True(store.TryCommitSubscriptionRefresh(in ticket, parsed, refreshedRaw, null, 1_700_000_002_000L, out _, out _, out _));
        AssertIncrementedAndRedacted("refreshedSubPass02");

        // 3. Subscription URL edit
        Assert.True(store.TryUpdateSubscriptionMetadata("sub-1", e => e.Url = "https://a.example/updatedSubUrlSecret03"));
        AssertIncrementedAndRedacted("updatedSubUrlSecret03");

        // 4. MainConfigYaml edit in UpdateSettings
        store.UpdateSettings(s => s.MainConfigYaml = "dns:\n  nameserver:\n    - https://dns.example/mainCfgYamlSecret04\n");
        AssertIncrementedAndRedacted("mainCfgYamlSecret04");

        // 5. SaveCustomRuleSet
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-1", Name = "CRS 1", Url = "https://rules.example/crsSaveSecret05",
            Target = "direct", Enabled = true, Rules = ["DOMAIN-SUFFIX,a.example,DIRECT"]
        });
        AssertIncrementedAndRedacted("crsSaveSecret05");

        // 6. Custom rule-set URL edit via SaveCustomRuleSet
        var crsUrlUpdate = store.GetCustomRuleSet("crs-1")!;
        crsUrlUpdate.Url = "https://rules.example/crsUpdatedSecret06";
        store.SaveCustomRuleSet(crsUrlUpdate);
        AssertIncrementedAndRedacted("crsUpdatedSecret06");

        // 7. SaveCustomNode
        var cn = store.SaveCustomNode(new CustomNodeRecord
        {
            Id = "cn-1", Enabled = true,
            Node = new ProxyNode { Name = "Custom-1", Type = "ss", Server = "cn1.example", Port = 8388, Cipher = "aes-256-gcm", Password = "customNodePass07" }
        });
        AssertIncrementedAndRedacted("customNodePass07");

        // 8. SaveCustomNodesBatch
        var batch = store.SaveCustomNodesBatch([
            new ProxyNode { Name = "Batch-1", Type = "ss", Server = "cn2.example", Port = 8388, Cipher = "aes-256-gcm", Password = "batchNodePass08" }
        ]);
        Assert.Single(batch);
        AssertIncrementedAndRedacted("batchNodePass08");

        // Verify byte-identical output across all secret sources combined
        const string combined =
            "a=refreshedSubPass02 b=updatedSubUrlSecret03 c=mainCfgYamlSecret04 " +
            "d=crsUpdatedSecret06 e=customNodePass07 f=batchNodePass08";
        var combinedRedacted = toolbox.RedactForExport(combined);
        var freshCombinedRedacted = new ToolboxService(store, core, api, () => Task.FromResult((new HydratedSubscription(), new BuiltCoreConfig()))).RedactForExport(combined);
        Assert.Equal(freshCombinedRedacted, combinedRedacted);
        Assert.DoesNotContain("refreshedSubPass02", combinedRedacted);
        Assert.DoesNotContain("updatedSubUrlSecret03", combinedRedacted);
        Assert.DoesNotContain("mainCfgYamlSecret04", combinedRedacted);
        Assert.DoesNotContain("crsUpdatedSecret06", combinedRedacted);
        Assert.DoesNotContain("customNodePass07", combinedRedacted);
        Assert.DoesNotContain("batchNodePass08", combinedRedacted);

        // 9. RemoveCustomNode, RemoveCustomRuleSet, RemoveSubscription each increment SecretMaterialVersion
        Assert.True(store.RemoveCustomNode(cn.Id));
        Assert.True(store.SecretMaterialVersion > prevSecretVer);
        prevSecretVer = store.SecretMaterialVersion;

        Assert.True(store.RemoveCustomRuleSet("crs-1"));
        Assert.True(store.SecretMaterialVersion > prevSecretVer);
        prevSecretVer = store.SecretMaterialVersion;

        Assert.True(store.RemoveSubscription("sub-1"));
        Assert.True(store.SecretMaterialVersion > prevSecretVer);
        prevSecretVer = store.SecretMaterialVersion;

        // 10. ReplaceSnapshot
        var snap = store.ExportSnapshot();
        snap.Subscriptions.Add(new HydratedSubscription
        {
            Id = "sub-snap", Name = "Snapshot Sub", Url = "https://snap.example/snapshotSecretToken09", Format = "clash",
            Nodes = [new ProxyNode { Name = "Snap-1", Type = "trojan", Server = "snap.example", Port = 443, Password = "snapshotNodePass09" }]
        });
        snap.ActiveSub = "sub-snap";
        prevBuilds = toolbox.SecretMatcherBuildCountForTest;
        store.ReplaceSnapshot(snap);
        AssertIncrementedAndRedacted("snapshotNodePass09");
    }

    [Fact]
    public void SecretMaterialVersion_FailedCommits_RollbackVersionCounter()
    {
        var dir = Path.Combine(_tempDir, "secret-ver-rollback");
        var store = new AppStore(dir);
        var ver0 = store.SecretMaterialVersion;
        var mut0 = store.StoreMutationVersion;

        store.BeforePersistIndexHookForTest = () => throw new IOException("Simulated disk write failure");
        try
        {
            Assert.Throws<IOException>(() =>
                store.UpdateSettings(s => s.MainConfigYaml = "dns:\n  nameserver:\n    - https://dns.example/failSecret01\n"));
            Assert.Equal(ver0, store.SecretMaterialVersion);
            Assert.Equal(mut0, store.StoreMutationVersion);

            Assert.Throws<IOException>(() =>
                store.SaveSubscription(new HydratedSubscription
                {
                    Id = "sub-fail", Name = "Fail Sub", Format = "clash",
                    Nodes = [new ProxyNode { Name = "F1", Type = "trojan", Server = "f1.example", Port = 443, Password = "failPass01" }]
                }));
            Assert.Equal(ver0, store.SecretMaterialVersion);
            Assert.Equal(mut0, store.StoreMutationVersion);

            Assert.Throws<IOException>(() =>
                store.SaveCustomNode(new CustomNodeRecord
                {
                    Id = "cn-fail", Enabled = true,
                    Node = new ProxyNode { Name = "CNFail", Type = "ss", Server = "cnf.example", Port = 8388, Cipher = "aes-256-gcm", Password = "failCnPass01" }
                }));
            Assert.Equal(ver0, store.SecretMaterialVersion);
            Assert.Equal(mut0, store.StoreMutationVersion);
        }
        finally
        {
            store.BeforePersistIndexHookForTest = null;
        }
    }

    [Fact]
    public void HarvestSecrets_AndRedactForExport_PreserveActiveCachedProfileForConfigBuildSnapshot()
    {
        var dir = Path.Combine(_tempDir, "secret-preserve-cache");
        var store = new AppStore(dir);

        for (var i = 0; i < 5; i++)
        {
            store.SaveSubscription(new HydratedSubscription
            {
                Id = $"sub-{i}",
                Name = $"Profile {i}",
                Url = $"https://p{i}.example/secretPathToken{i:D2}",
                Format = "clash",
                Nodes =
                [
                    new ProxyNode
                    {
                        Name = $"Node-{i}", Type = "trojan", Server = $"s{i}.example",
                        Port = 443, Password = $"sub{i}SecretPasswordToken"
                    }
                ]
            }, makeActiveIfNone: i == 0);
        }

        // Warm _cachedProfile specifically on the active profile ("sub-0")
        var active = store.GetSubscription("sub-0");
        Assert.NotNull(active);
        Assert.Equal("sub-0", store.CachedProfileIdForTest);

        // Non-evicting read of another subscription returns full payload without evicting _cachedProfile
        var other = store.GetSubscription("sub-3", populateCache: false);
        Assert.NotNull(other);
        Assert.Equal("sub3SecretPasswordToken", Assert.Single(other!.Nodes).Password);
        Assert.Equal("sub-0", store.CachedProfileIdForTest);

        // Non-evicting read of the cached active profile still hits _cachedProfile
        var hit = store.GetSubscription("sub-0", populateCache: false);
        Assert.NotNull(hit);
        Assert.Equal("sub0SecretPasswordToken", Assert.Single(hit!.Nodes).Password);
        Assert.Equal("sub-0", store.CachedProfileIdForTest);

        using var core = new CoreManager(store);
        using var api = new ClashApiClient();
        var toolbox = new ToolboxService(store, core, api, () => Task.FromResult((active!, new BuiltCoreConfig())));

        // HarvestSecrets and RedactForExport scan all 5 subscriptions without evicting sub-0 from _cachedProfile
        var secrets = toolbox.HarvestSecrets();
        Assert.Contains("sub4SecretPasswordToken", secrets);
        Assert.Equal("sub-0", store.CachedProfileIdForTest);

        var redacted = toolbox.RedactForExport("leak sub4SecretPasswordToken and secretPathToken04");
        Assert.DoesNotContain("sub4SecretPasswordToken", redacted);
        Assert.DoesNotContain("secretPathToken04", redacted);
        Assert.Equal("sub-0", store.CachedProfileIdForTest);

        // CaptureConfigBuildSnapshot must hit _cachedProfile without pinning/reading disk
        int pinnedDuringHydrate = -1;
        store.AfterSnapshotLockBeforeHydrateHookForTest = () => pinnedDuringHydrate = store.PinnedSnapshotFileCount;
        try
        {
            var buildSnap = store.CaptureConfigBuildSnapshot();
            Assert.NotNull(buildSnap.ActiveSub);
            Assert.Equal("sub-0", buildSnap.ActiveSub!.Id);
            Assert.Equal("Node-0", Assert.Single(buildSnap.ActiveSub.Nodes).Name);
            Assert.Equal(0, pinnedDuringHydrate);
        }
        finally
        {
            store.AfterSnapshotLockBeforeHydrateHookForTest = null;
        }
    }

    [Fact]
    public async Task RedactForExportAsync_AndExportDiagnosticBundleAsync_ColdCacheYieldBeforeHarvest_AndMatchSyncOutput()
    {
        var dir = Path.Combine(_tempDir, "secret-async-yield");
        var store = new AppStore(dir);
        var sub = store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-async-1",
            Name = "Async Profile",
            Url = "https://sub.example.com/api/asyncYieldUrlSecret01?token=asyncTok01",
            Format = "clash",
            Nodes =
            [
                new ProxyNode
                {
                    Name = "HK-Async",
                    Type = "trojan",
                    Server = "hk-async.secret.example",
                    Port = 443,
                    Password = "asyncYieldNodePass01"
                }
            ]
        }, makeActiveIfNone: true);

        using var core = new CoreManager(store);
        using var api = new ClashApiClient();
        const string sample = "server=hk-async.secret.example pass=asyncYieldNodePass01 url=asyncYieldUrlSecret01";

        // 1. Cold-cache RedactForExportAsync must yield before HarvestSecrets runs and match sync RedactForExport
        var toolbox1 = new ToolboxService(store, core, api, () => Task.FromResult((sub, new BuiltCoreConfig())));
        using var entered1 = new ManualResetEventSlim(false);
        using var release1 = new ManualResetEventSlim(false);
        var callerThreadId = Environment.CurrentManagedThreadId;
        var harvestThreadId = -1;
        toolbox1.BeforeHarvestSecretsHookForTest = () =>
        {
            harvestThreadId = Environment.CurrentManagedThreadId;
            entered1.Set();
            Assert.True(release1.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting to release HarvestSecrets gate.");
        };

        var redactTask = toolbox1.RedactForExportAsync(sample);
        Assert.False(redactTask.IsCompleted);
        Assert.True(entered1.Wait(TimeSpan.FromSeconds(5)), "Background HarvestSecrets did not start in time.");
        Assert.False(redactTask.IsCompleted);
        release1.Set();

        var asyncRedacted = await redactTask;
        toolbox1.BeforeHarvestSecretsHookForTest = null;
        Assert.NotEqual(callerThreadId, harvestThreadId);
        Assert.DoesNotContain("asyncYieldNodePass01", asyncRedacted);
        Assert.DoesNotContain("asyncYieldUrlSecret01", asyncRedacted);
        Assert.Equal(1, toolbox1.SecretMatcherBuildCountForTest);

        // Warm cache hit on sync RedactForExport produces identical output without rebuilding
        var syncRedacted = toolbox1.RedactForExport(sample);
        Assert.Equal(syncRedacted, asyncRedacted);
        Assert.Equal(1, toolbox1.SecretMatcherBuildCountForTest);

        // Warm cache hit on async RedactForExportAsync completes synchronously without rebuilding
        var warmTask = toolbox1.RedactForExportAsync(sample);
        Assert.True(warmTask.IsCompletedSuccessfully);
        Assert.Equal(syncRedacted, await warmTask);
        Assert.Equal(1, toolbox1.SecretMatcherBuildCountForTest);

        // 2. Cold-cache ExportDiagnosticBundleAsync must also yield before HarvestSecrets runs
        core.AppendGuiLog($"diag log leaking {sample}");
        var toolbox2 = new ToolboxService(store, core, api, () => Task.FromResult((sub, new BuiltCoreConfig())));
        using var entered2 = new ManualResetEventSlim(false);
        using var release2 = new ManualResetEventSlim(false);
        var bundleHarvestThreadId = -1;
        toolbox2.BeforeHarvestSecretsHookForTest = () =>
        {
            bundleHarvestThreadId = Environment.CurrentManagedThreadId;
            entered2.Set();
            Assert.True(release2.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting to release bundle HarvestSecrets gate.");
        };

        var bundlePath = Path.Combine(dir, "cold-cache-diag-bundle.json");
        var bundleCallerThreadId = Environment.CurrentManagedThreadId;
        var exportTask = toolbox2.ExportDiagnosticBundleAsync(bundlePath, systemProxyOn: false);
        Assert.False(exportTask.IsCompleted);
        Assert.True(entered2.Wait(TimeSpan.FromSeconds(5)), "Background bundle HarvestSecrets did not start in time.");
        Assert.False(exportTask.IsCompleted);
        release2.Set();

        var exportedPath = await exportTask;
        toolbox2.BeforeHarvestSecretsHookForTest = null;
        Assert.Equal(bundlePath, exportedPath);
        Assert.NotEqual(bundleCallerThreadId, bundleHarvestThreadId);
        Assert.Equal(1, toolbox2.SecretMatcherBuildCountForTest);

        var bundleJson = await File.ReadAllTextAsync(bundlePath);
        Assert.DoesNotContain("asyncYieldNodePass01", bundleJson);
        Assert.DoesNotContain("asyncYieldUrlSecret01", bundleJson);
    }

    [Fact]
    public async Task RedactForExportAsync_CoalescesConcurrentMisses_RecoversAfterFailure_AndIgnoresStaleRebuild()
    {
        var dir = Path.Combine(_tempDir, "secret-async-coalesce");
        var store = new AppStore(dir);
        var sub = store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-c-1",
            Name = "Coalesce Profile 1",
            Url = "https://sub.example.com/api/coalesceSecretV1",
            Format = "clash",
            Nodes =
            [
                new ProxyNode
                {
                    Name = "Node-1",
                    Type = "trojan",
                    Server = "c1.secret.example",
                    Port = 443,
                    Password = "coalescePasswordV1"
                }
            ]
        }, makeActiveIfNone: true);

        using var core = new CoreManager(store);
        using var api = new ClashApiClient();
        const string sampleV1 = "leak coalescePasswordV1 coalesceSecretV1";

        // 1. Concurrent cold-cache misses coalesce into a single build; canceling one caller does not break others
        var toolbox1 = new ToolboxService(store, core, api, () => Task.FromResult((sub, new BuiltCoreConfig())));
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        toolbox1.BeforeHarvestSecretsHookForTest = () =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        };

        using var cancelOneCts = new CancellationTokenSource();
        var canceledTask = toolbox1.RedactForExportAsync(sampleV1, cancelOneCts.Token);
        var concurrentTasks = Enumerable.Range(0, 5)
            .Select(_ => toolbox1.RedactForExportAsync(sampleV1))
            .ToArray();

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        cancelOneCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledTask);

        release.Set();
        var results = await Task.WhenAll(concurrentTasks);
        toolbox1.BeforeHarvestSecretsHookForTest = null;

        Assert.Equal(1, toolbox1.SecretMatcherBuildCountForTest);
        var expectedV1 = toolbox1.RedactForExport(sampleV1);
        Assert.All(results, r => Assert.Equal(expectedV1, r));
        Assert.DoesNotContain("coalescePasswordV1", expectedV1);

        // 2. Pre-canceled token rejects immediately without starting a build
        var toolboxCanceled = new ToolboxService(store, core, api, () => Task.FromResult((sub, new BuiltCoreConfig())));
        using var preCanceled = new CancellationTokenSource();
        preCanceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => toolboxCanceled.RedactForExportAsync(sampleV1, preCanceled.Token));
        Assert.Equal(0, toolboxCanceled.SecretMatcherBuildCountForTest);

        // 3. Failure during HarvestSecrets clears in-flight rebuild so subsequent call retries and succeeds
        var toolboxRetry = new ToolboxService(store, core, api, () => Task.FromResult((sub, new BuiltCoreConfig())));
        var shouldThrow = true;
        toolboxRetry.BeforeHarvestSecretsHookForTest = () =>
        {
            if (shouldThrow)
            {
                throw new InvalidOperationException("transient harvest failure");
            }
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => toolboxRetry.RedactForExportAsync(sampleV1));
        Assert.Equal(0, toolboxRetry.SecretMatcherBuildCountForTest);

        shouldThrow = false;
        var recovered = await toolboxRetry.RedactForExportAsync(sampleV1);
        toolboxRetry.BeforeHarvestSecretsHookForTest = null;
        Assert.Equal(expectedV1, recovered);
        Assert.Equal(1, toolboxRetry.SecretMatcherBuildCountForTest);

        // 4. Stale rebuild finishing after SecretMaterialVersion advances must NOT overwrite the newer cached matcher
        var toolboxStale = new ToolboxService(store, core, api, () => Task.FromResult((sub, new BuiltCoreConfig())));
        using var staleEntered = new ManualResetEventSlim(false);
        using var staleRelease = new ManualResetEventSlim(false);
        var harvestCalls = 0;
        toolboxStale.BeforeHarvestSecretsHookForTest = () =>
        {
            if (Interlocked.Increment(ref harvestCalls) == 1)
            {
                staleEntered.Set();
                Assert.True(staleRelease.Wait(TimeSpan.FromSeconds(5)));
            }
        };

        var staleTask = toolboxStale.RedactForExportAsync(sampleV1);
        Assert.True(staleEntered.Wait(TimeSpan.FromSeconds(5)));

        // Advance SecretMaterialVersion with a new secret while build #1 is paused
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-c-2",
            Name = "Coalesce Profile 2",
            Url = "https://sub.example.com/api/coalesceSecretV2",
            Format = "clash",
            Nodes =
            [
                new ProxyNode
                {
                    Name = "Node-2",
                    Type = "trojan",
                    Server = "c2.secret.example",
                    Port = 443,
                    Password = "coalescePasswordV2"
                }
            ]
        });

        const string sampleV2 = "leak coalescePasswordV2 coalesceSecretV2";
        var freshV2 = await toolboxStale.RedactForExportAsync(sampleV2);
        Assert.DoesNotContain("coalescePasswordV2", freshV2);
        Assert.DoesNotContain("coalesceSecretV2", freshV2);

        // Release stale build #1; it must not overwrite the newer V2 cache entry
        staleRelease.Set();
        await staleTask;
        toolboxStale.BeforeHarvestSecretsHookForTest = null;

        Assert.Equal(2, toolboxStale.SecretMatcherBuildCountForTest);
        var cachedV2 = await toolboxStale.RedactForExportAsync(sampleV2);
        Assert.Equal(freshV2, cachedV2);
        Assert.Equal(2, toolboxStale.SecretMatcherBuildCountForTest);
    }

    [Fact]
    public async Task RedactForExport_SyncAndAsyncCoalesceSingleFlight_AndBackgroundWarmupRefreshesOnStoreMutation()
    {
        var dir = Path.Combine(_tempDir, "secret-sync-async-coalesce");
        var store = new AppStore(dir);
        var sub = store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-sa-1",
            Name = "SyncAsync Profile",
            Url = "https://sub.example.com/api/syncAsyncSecret01",
            Format = "clash",
            Nodes =
            [
                new ProxyNode
                {
                    Name = "Node-1",
                    Type = "trojan",
                    Server = "sa1.secret.example",
                    Port = 443,
                    Password = "syncAsyncPassword01"
                }
            ]
        }, makeActiveIfNone: true);

        using var core = new CoreManager(store);
        using var api = new ClashApiClient();
        const string sample = "leak syncAsyncPassword01 syncAsyncSecret01";

        // 1. Async caller starts rebuild; concurrent sync caller joins the same in-flight task
        var tbAsyncFirst = new ToolboxService(store, core, api, () => Task.FromResult((sub, new BuiltCoreConfig())));
        using var entered1 = new ManualResetEventSlim(false);
        using var release1 = new ManualResetEventSlim(false);
        tbAsyncFirst.BeforeHarvestSecretsHookForTest = () =>
        {
            entered1.Set();
            Assert.True(release1.Wait(TimeSpan.FromSeconds(5)));
        };

        var asyncTask1 = tbAsyncFirst.RedactForExportAsync(sample);
        Assert.True(entered1.Wait(TimeSpan.FromSeconds(5)));
        var syncJoinedTask = Task.Run(() => tbAsyncFirst.RedactForExport(sample));
        await Task.Delay(30);
        Assert.False(syncJoinedTask.IsCompleted);
        release1.Set();

        var asyncRes1 = await asyncTask1;
        var syncRes1 = await syncJoinedTask;
        tbAsyncFirst.BeforeHarvestSecretsHookForTest = null;
        Assert.Equal(asyncRes1, syncRes1);
        Assert.DoesNotContain("syncAsyncPassword01", syncRes1);
        Assert.DoesNotContain("syncAsyncSecret01", syncRes1);
        Assert.Equal(1, tbAsyncFirst.SecretMatcherBuildCountForTest);

        // 2. Sync caller starts rebuild; concurrent async callers join the sync caller's published task
        var tbSyncFirst = new ToolboxService(store, core, api, () => Task.FromResult((sub, new BuiltCoreConfig())));
        using var entered2 = new ManualResetEventSlim(false);
        using var release2 = new ManualResetEventSlim(false);
        tbSyncFirst.BeforeHarvestSecretsHookForTest = () =>
        {
            entered2.Set();
            Assert.True(release2.Wait(TimeSpan.FromSeconds(5)));
        };

        var syncOwnerTask = Task.Run(() => tbSyncFirst.RedactForExport(sample));
        Assert.True(entered2.Wait(TimeSpan.FromSeconds(5)));
        var joinedAsyncTasks = Enumerable.Range(0, 4)
            .Select(_ => tbSyncFirst.RedactForExportAsync(sample))
            .ToArray();
        Assert.All(joinedAsyncTasks, t => Assert.False(t.IsCompleted));
        release2.Set();

        var syncOwnerRes = await syncOwnerTask;
        var joinedAsyncResults = await Task.WhenAll(joinedAsyncTasks);
        tbSyncFirst.BeforeHarvestSecretsHookForTest = null;
        Assert.Equal(asyncRes1, syncOwnerRes);
        Assert.All(joinedAsyncResults, r => Assert.Equal(asyncRes1, r));
        Assert.Equal(1, tbSyncFirst.SecretMatcherBuildCountForTest);

        // 3. Sync caller failure propagates to joined async caller and clears slot for retry
        var tbSyncFail = new ToolboxService(store, core, api, () => Task.FromResult((sub, new BuiltCoreConfig())));
        using var entered3 = new ManualResetEventSlim(false);
        using var release3 = new ManualResetEventSlim(false);
        var failOnce = true;
        tbSyncFail.BeforeHarvestSecretsHookForTest = () =>
        {
            if (failOnce)
            {
                entered3.Set();
                Assert.True(release3.Wait(TimeSpan.FromSeconds(5)));
                throw new InvalidOperationException("sync harvest boom");
            }
        };

        var failingSync = Task.Run(() => tbSyncFail.RedactForExport(sample));
        Assert.True(entered3.Wait(TimeSpan.FromSeconds(5)));
        var failingAsync = tbSyncFail.RedactForExportAsync(sample);
        release3.Set();

        await Assert.ThrowsAsync<InvalidOperationException>(() => failingSync);
        await Assert.ThrowsAsync<InvalidOperationException>(() => failingAsync);
        Assert.Equal(0, tbSyncFail.SecretMatcherBuildCountForTest);

        failOnce = false;
        var recovered = tbSyncFail.RedactForExport(sample);
        tbSyncFail.BeforeHarvestSecretsHookForTest = null;
        Assert.Equal(asyncRes1, recovered);
        Assert.Equal(1, tbSyncFail.SecretMatcherBuildCountForTest);

        // 4. DartController background warm-up triggers on AppStore secret-bearing mutations without blocking caller
        using var ctrl = new DartController(Path.Combine(_tempDir, "secret-warmup-ctrl"));
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-warm-1",
            Name = "Warm Profile 1",
            Url = "https://sub.example.com/api/warmUrlSecret01",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "W1", Type = "trojan", Server = "w1.example", Port = 443, Password = "warmNodePass01" }]
        }, makeActiveIfNone: true);
        _ = ctrl.Store.GetSubscription("sub-warm-1");
        Assert.Equal("sub-warm-1", ctrl.Store.CachedProfileIdForTest);

        // Initial warm populates _secretCache
        var initial = ctrl.Toolbox.RedactForExport("warmNodePass01");
        Assert.DoesNotContain("warmNodePass01", initial);
        Assert.Equal(1, ctrl.Toolbox.SecretMatcherBuildCountForTest);

        using var warmupEntered = new ManualResetEventSlim(false);
        using var warmupRelease = new ManualResetEventSlim(false);
        var mutationThreadId = Environment.CurrentManagedThreadId;
        var warmupThreadId = -1;
        ctrl.Toolbox.BeforeHarvestSecretsHookForTest = () =>
        {
            warmupThreadId = Environment.CurrentManagedThreadId;
            warmupEntered.Set();
            Assert.True(warmupRelease.Wait(TimeSpan.FromSeconds(5)));
        };

        // Mutation must return immediately while background warm-up is gated
        ctrl.Store.SetSubscriptionOverrideYaml(
            "sub-warm-1",
            "dns:\n  nameserver:\n    - https://dns.example/overrideWarmSecret02\n");
        Assert.True(warmupEntered.Wait(TimeSpan.FromSeconds(5)), "Expected background warm-up to start after SetSubscriptionOverrideYaml.");
        Assert.NotEqual(mutationThreadId, warmupThreadId);
        warmupRelease.Set();

        // Subsequent redaction joins or hits the warmed cache with exactly 1 additional build
        var afterWarm = await ctrl.Toolbox.RedactForExportAsync("leak overrideWarmSecret02 warmNodePass01");
        ctrl.Toolbox.BeforeHarvestSecretsHookForTest = null;
        Assert.DoesNotContain("overrideWarmSecret02", afterWarm);
        Assert.DoesNotContain("warmNodePass01", afterWarm);
        Assert.Equal(2, ctrl.Toolbox.SecretMatcherBuildCountForTest);
    }

    [Fact]
    public void HarvestMainConfigSecrets_ReusesMainConfigCacheAndBoundedLruCache_WithoutReparsingYaml()
    {
        CoreConfigBuilder.ClearHarvestedYamlSecretsCacheForTest();
        const string mainYaml = """
            mixed-port: 7890
            authentication:
              - "alice:mainAuthSecret01"
            dns:
              nameserver:
                - https://dns.example/mainDnsSecret01
            custom:
              secret: mainNestedSecret01
            """;
        const string globalMergeYaml = """
            dns:
              fallback:
                - https://fallback.example/globalMergeSecret02
            extra:
              secret: globalNestedSecret02
            """;
        const string overrideYaml = """
            authentication:
              - "bob:overrideAuthSecret03"
            dns:
              nameserver-policy:
                "+.corp.internal": https://corp.example/overrideDnsSecret03
            """;

        // Warm _cachedMainConfig via ComputeMainConfigTopologyKey before calling HarvestMainConfigSecrets
        _ = CoreConfigBuilder.ComputeMainConfigTopologyKey(mainYaml);

        var parseCount = 0;
        CoreConfigBuilder.RestrictedYamlParseObserverForTest = _ => Interlocked.Increment(ref parseCount);
        try
        {
            List<string> mainSecrets = [], mainUrls = [];
            CoreConfigBuilder.HarvestMainConfigSecrets(mainYaml, s => { if (s != null) mainSecrets.Add(s); }, u => { if (u != null) mainUrls.Add(u); });
            Assert.Equal(0, parseCount);
            Assert.Contains("mainAuthSecret01", mainSecrets);
            Assert.Contains("mainNestedSecret01", mainSecrets);
            Assert.Contains("https://dns.example/mainDnsSecret01", mainUrls);

            // Second call hits bounded LRU cache with 0 parses and identical output
            List<string> mainSecrets2 = [], mainUrls2 = [];
            CoreConfigBuilder.HarvestMainConfigSecrets(mainYaml, s => { if (s != null) mainSecrets2.Add(s); }, u => { if (u != null) mainUrls2.Add(u); });
            Assert.Equal(0, parseCount);
            Assert.Equal(mainSecrets, mainSecrets2);
            Assert.Equal(mainUrls, mainUrls2);

            // GlobalProfileMergeYaml and OverrideYaml parse once each, then reuse cache with 0 parses
            List<string> mergeSecrets1 = [], mergeUrls1 = [];
            CoreConfigBuilder.HarvestMainConfigSecrets(globalMergeYaml, s => { if (s != null) mergeSecrets1.Add(s); }, u => { if (u != null) mergeUrls1.Add(u); });
            Assert.Equal(1, parseCount);
            Assert.Contains("globalNestedSecret02", mergeSecrets1);
            Assert.Contains("https://fallback.example/globalMergeSecret02", mergeUrls1);

            List<string> mergeSecrets2 = [], mergeUrls2 = [];
            CoreConfigBuilder.HarvestMainConfigSecrets(globalMergeYaml, s => { if (s != null) mergeSecrets2.Add(s); }, u => { if (u != null) mergeUrls2.Add(u); });
            Assert.Equal(1, parseCount);
            Assert.Equal(mergeSecrets1, mergeSecrets2);
            Assert.Equal(mergeUrls1, mergeUrls2);

            List<string> ovSecrets1 = [], ovUrls1 = [];
            CoreConfigBuilder.HarvestMainConfigSecrets(overrideYaml, s => { if (s != null) ovSecrets1.Add(s); }, u => { if (u != null) ovUrls1.Add(u); });
            Assert.Equal(2, parseCount);
            Assert.Contains("overrideAuthSecret03", ovSecrets1);
            Assert.Contains("https://corp.example/overrideDnsSecret03", ovUrls1);

            List<string> ovSecrets2 = [], ovUrls2 = [];
            CoreConfigBuilder.HarvestMainConfigSecrets(overrideYaml, s => { if (s != null) ovSecrets2.Add(s); }, u => { if (u != null) ovUrls2.Add(u); });
            Assert.Equal(2, parseCount);
            Assert.Equal(ovSecrets1, ovSecrets2);
            Assert.Equal(ovUrls1, ovUrls2);

            // Cache remains strictly bounded when many unique overrides are processed
            for (var i = 0; i < 50; i++)
            {
                var uniqueYaml = $"extra:\n  secret: boundedSecretValue_{i:D3}\n";
                CoreConfigBuilder.HarvestMainConfigSecrets(uniqueYaml, static _ => { }, static _ => { });
            }
            Assert.True(CoreConfigBuilder.HarvestedYamlSecretsCacheCountForTest <= 32,
                $"Expected bounded YAML secrets cache <= 32 entries, got {CoreConfigBuilder.HarvestedYamlSecretsCacheCountForTest}.");
        }
        finally
        {
            CoreConfigBuilder.RestrictedYamlParseObserverForTest = null;
        }
    }

    [Fact]
    public async Task ControlPipeServer_AsyncRpcHandlers_YieldBeforeColdSecretHarvest_AndRedactAllPaths()
    {
        const string secretPass = "ctrlAsyncRpcPass987";
        const string secretUrl = "https://provider.example/sub/ctrlAsyncRpcTok987";

        using var ctrl1 = new DartController(Path.Combine(_tempDir, "ctrl-rpc-logs"));
        ctrl1.Store.UpdateSettings(s => s.ControlMode = ControlConstants.ModeReadOnly);
        ctrl1.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-rpc-1",
            Name = "RPC Profile",
            Url = secretUrl,
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK-1", Type = "trojan", Server = "rpc.secret.example", Port = 443, Password = secretPass }]
        }, makeActiveIfNone: true);
        for (var i = 0; i < 5; i++)
            ctrl1.Core.AppendGuiLog($"log-{i} pass={secretPass} url={secretUrl}");

        // 1. Cold-cache list_logs yields before HarvestSecrets runs and redacts every log line with 1 build
        using var enteredLogs = new ManualResetEventSlim(false);
        using var releaseLogs = new ManualResetEventSlim(false);
        var callerThread1 = Environment.CurrentManagedThreadId;
        var harvestThread1 = -1;
        ctrl1.Toolbox.BeforeHarvestSecretsHookForTest = () =>
        {
            harvestThread1 = Environment.CurrentManagedThreadId;
            enteredLogs.Set();
            Assert.True(releaseLogs.Wait(TimeSpan.FromSeconds(5)));
        };

        var logsTask = ctrl1.ControlServer.DispatchRequestAsync(
            new() { Id = "r1", Method = "list_logs", Params = new() { Limit = 10 } }, default);
        Assert.False(logsTask.IsCompleted);
        Assert.True(enteredLogs.Wait(TimeSpan.FromSeconds(5)));
        Assert.False(logsTask.IsCompleted);
        releaseLogs.Set();

        var logsResp = await logsTask;
        ctrl1.Toolbox.BeforeHarvestSecretsHookForTest = null;
        Assert.True(logsResp.Ok);
        Assert.NotEqual(callerThread1, harvestThread1);
        Assert.Equal(1, ctrl1.Toolbox.SecretMatcherBuildCountForTest);
        Assert.NotEmpty(logsResp.Data!.TrafficContext!.Logs);
        Assert.All(logsResp.Data.TrafficContext.Logs, l =>
        {
            Assert.DoesNotContain(secretPass, l.Message);
            Assert.DoesNotContain("ctrlAsyncRpcTok987", l.Message);
        });

        // 2. Cold-cache error catch path yields before HarvestSecrets, redacts secret from error, and honors CancellationToken
        using var ctrl2 = new DartController(Path.Combine(_tempDir, "ctrl-rpc-err"));
        ctrl2.Store.UpdateSettings(s => s.ControlMode = ControlConstants.ModeReadWrite);
        ctrl2.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-rpc-2",
            Name = "RPC Err Profile",
            Url = secretUrl,
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK-2", Type = "trojan", Server = "rpc2.secret.example", Port = 443, Password = secretPass }]
        }, makeActiveIfNone: true);

        using var enteredErr = new ManualResetEventSlim(false);
        using var releaseErr = new ManualResetEventSlim(false);
        var callerThread2 = Environment.CurrentManagedThreadId;
        var harvestThread2 = -1;
        ctrl2.Toolbox.BeforeHarvestSecretsHookForTest = () =>
        {
            harvestThread2 = Environment.CurrentManagedThreadId;
            enteredErr.Set();
            Assert.True(releaseErr.Wait(TimeSpan.FromSeconds(5)));
        };

        var errTask = ctrl2.ControlServer.DispatchRequestAsync(
            new() { Id = "r2", Method = "select_node", Params = new() { Node = $"missing-{secretPass}" } }, default);
        Assert.False(errTask.IsCompleted);
        Assert.True(enteredErr.Wait(TimeSpan.FromSeconds(5)));
        Assert.False(errTask.IsCompleted);
        releaseErr.Set();

        var errResp = await errTask;
        ctrl2.Toolbox.BeforeHarvestSecretsHookForTest = null;
        Assert.False(errResp.Ok);
        Assert.Equal("not_found", errResp.ErrorCode);
        Assert.NotEqual(callerThread2, harvestThread2);
        Assert.DoesNotContain(secretPass, errResp.Error);
        Assert.Equal(1, ctrl2.Toolbox.SecretMatcherBuildCountForTest);

        // 3. Cold-cache diagnose_network yields before HarvestSecrets and redacts check details
        using var ctrl3 = new DartController(Path.Combine(_tempDir, "ctrl-rpc-diag"));
        ctrl3.Store.UpdateSettings(s => s.ControlMode = ControlConstants.ModeReadOnly);
        ctrl3.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-rpc-3",
            Name = "RPC Diag Profile",
            Url = secretUrl,
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK-3", Type = "trojan", Server = "rpc3.secret.example", Port = 443, Password = secretPass }]
        }, makeActiveIfNone: true);
        ctrl3.Toolbox.ProbePortOverrideForTest = static (_, _) => Task.FromResult((false, 1L));
        ctrl3.Toolbox.ProbeSystemDnsOverrideForTest = static (host, _) => Task.FromResult(new DnsProbeItem
        {
            Id = "system", Address = host, Via = "system", Status = "pass", Answers = ["1.1.1.1"], DurationMs = 1
        });
        ctrl3.Toolbox.ProbeEgressIpOverrideForTest = static (_, _) =>
            Task.FromResult<(string?, long, string?)>((null, 1L, $"proxy error with {secretPass}"));

        using var enteredDiag = new ManualResetEventSlim(false);
        using var releaseDiag = new ManualResetEventSlim(false);
        ctrl3.Toolbox.BeforeHarvestSecretsHookForTest = () =>
        {
            enteredDiag.Set();
            Assert.True(releaseDiag.Wait(TimeSpan.FromSeconds(5)));
        };

        var diagTask = ctrl3.ControlServer.DispatchRequestAsync(new() { Id = "r3", Method = "diagnose_network" }, default);
        Assert.True(enteredDiag.Wait(TimeSpan.FromSeconds(5)));
        Assert.False(diagTask.IsCompleted);
        releaseDiag.Set();

        var diagResp = await diagTask;
        ctrl3.Toolbox.BeforeHarvestSecretsHookForTest = null;
        Assert.True(diagResp.Ok);
        Assert.Equal(1, ctrl3.Toolbox.SecretMatcherBuildCountForTest);
        Assert.All(diagResp.Data!.Diagnostics!.Checks, c => Assert.DoesNotContain(secretPass, c.Detail));
    }

    [Fact]
    public void AppStore_BindAddressValidationRepair_Fingerprint_And_ClashConfigsAotJson()
    {
        var dir = Path.Combine(_tempDir, "lan-store");
        var store = new AppStore(dir);

        // Default settings
        var def = store.GetSettings();
        Assert.False(def.AllowLan);
        Assert.Equal("*", def.BindAddress);

        // RepairSettings fixes invalid BindAddress to '*'
        var broken = new AppSettings { BindAddress = "bad-bind-host" };
        Assert.True(AppStore.RepairSettings(broken));
        Assert.Equal("*", broken.BindAddress);

        // ValidateSettingsCandidate rejects explicitly invalid non-empty BindAddress
        Assert.Throws<ArgumentException>(() => store.UpdateSettings(s => s.BindAddress = "not-an-ip"));
        Assert.Throws<ArgumentException>(() => store.UpdateSettings(s => s.BindAddress = "12345"));

        // Valid updates persist and change ConfigInputSnapshot fingerprint
        var snap0 = ConfigInputSnapshot.Create("p1", "h1", [], 0, 0, [], store.GetSettings(), "Auto", null);
        store.UpdateSettings(s => { s.AllowLan = true; s.BindAddress = "192.168.1.44"; });
        var snap1 = ConfigInputSnapshot.Create("p1", "h1", [], 0, 0, [], store.GetSettings(), "Auto", null);
        store.UpdateSettings(s => s.BindAddress = "10.0.0.8");
        var snap2 = ConfigInputSnapshot.Create("p1", "h1", [], 0, 0, [], store.GetSettings(), "Auto", null);

        Assert.NotEqual(snap0.Fingerprint, snap1.Fingerprint);
        Assert.NotEqual(snap1.Fingerprint, snap2.Fingerprint);

        // ClashConfigsResponse deserializes allow-lan and bind-address via NativeAOT DartJsonContext
        const string json = """{"mode":"rule","log-level":"info","allow-lan":true,"bind-address":"192.168.1.44","tun":{"enable":false}}""";
        var cfg = JsonSerializer.Deserialize(json, DartJsonContext.Default.ClashConfigsResponse);
        Assert.NotNull(cfg);
        Assert.True(cfg!.AllowLan);
        Assert.Equal("192.168.1.44", cfg.BindAddress);
    }

    [Fact]
    public async Task DartController_AllowLanAndBindAddress_LivePatchAndHttp403FallbackToRestart()
    {
        var dir = Path.Combine(_tempDir, "lan-live-patch");
        Directory.CreateDirectory(dir);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var return403 = 0;
        var patchBodies = new ConcurrentQueue<string>();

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
                            var read = await stream.ReadAsync(buf, serverCts.Token);
                            if (read <= 0) return;
                            var raw = Encoding.UTF8.GetString(buf, 0, read);
                            var headerEnd = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                            var firstLine = raw.Split("\r\n", 2)[0];
                            if (firstLine.StartsWith("PATCH /configs ", StringComparison.Ordinal))
                            {
                                var body = headerEnd >= 0 ? raw[(headerEnd + 4)..] : "";
                                patchBodies.Enqueue(body);
                                if (Volatile.Read(ref return403) == 1)
                                {
                                    var err = Encoding.UTF8.GetBytes(
                                        "HTTP/1.1 403 Forbidden\r\nContent-Type: application/json\r\nContent-Length: 43\r\nConnection: close\r\n\r\n{\"message\":\"disabled in service mode\"}     ");
                                    await stream.WriteAsync(err, serverCts.Token);
                                    return;
                                }
                            }
                            var ok = Encoding.UTF8.GetBytes("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n");
                            await stream.WriteAsync(ok, serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        try
        {
            using var ctrl = new DartController(dir, bundledBinDirectory: dir);
            ctrl.Store.UpdateSettings(s => s.ClashApiPort = port);
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-lan-rt",
                Name = "LanRuntime",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "HK-01", Type = "socks5", Server = "127.0.0.1", Port = 1080 }],
                ClashRules = ["MATCH,PROXY"]
            }, makeActiveIfNone: true);
            ctrl.AttachMockRunningCoreForTest(apiPort: port, initTopology: true);

            var lifecycle0 = ctrl.Runtime.LifecycleEntryCount;

            // 1. Live PATCH /configs succeeds in standard mode without entering CoreLifecycleLane
            var hotAllow = await ctrl.SetAllowLanAsync(true);
            Assert.True(hotAllow);
            Assert.True(ctrl.Runtime.RunningTopology?.AllowLan);
            Assert.Equal("*", ctrl.Runtime.RunningTopology?.BindAddress);
            Assert.Equal(lifecycle0, ctrl.Runtime.LifecycleEntryCount);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);

            var hotBind = await ctrl.SetBindAddressAsync("192.168.1.50");
            Assert.True(hotBind);
            Assert.True(ctrl.Runtime.RunningTopology?.AllowLan);
            Assert.Equal("192.168.1.50", ctrl.Runtime.RunningTopology?.BindAddress);
            Assert.Equal(lifecycle0, ctrl.Runtime.LifecycleEntryCount);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConfigApplyState);

            var bodies = patchBodies.ToArray();
            Assert.Contains(bodies, b => b.Contains("\"allow-lan\":true", StringComparison.Ordinal) && b.Contains("\"bind-address\":\"*\"", StringComparison.Ordinal));
            Assert.Contains(bodies, b => b.Contains("\"allow-lan\":true", StringComparison.Ordinal) && b.Contains("\"bind-address\":\"192.168.1.50\"", StringComparison.Ordinal));

            // 2. HTTP 403 from --disable-http-config-reload in elevated TUN mode falls back to RestartCoreIfRunningAsync (CoreLifecycleLane)
            Volatile.Write(ref return403, 1);
            try { await ctrl.SetAllowLanAsync(false); } catch { /* mock core has no fletch.exe binary for full restart */ }
            Assert.True(ctrl.Runtime.LifecycleEntryCount > lifecycle0);
            Assert.False(ctrl.Store.GetSettings().AllowLan);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    [Fact]
    public async Task AppStore_ConcurrentReaders_DoNotBlockDuringSlowDiskPersist_AndFaultLeavesStateUntouched()
    {
        var dir = Path.Combine(_tempDir, "writer-reader-split");
        var store = new AppStore(dir);

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-1",
            Name = "Original Name",
            Url = "https://example.com/sub1.yaml",
            Format = "clash",
            Raw = "proxies:\n  - { name: OrigNode, type: ss, server: 1.1.1.1, port: 443, cipher: aes-256-gcm, password: p1 }\n",
            Nodes =
            [
                new ProxyNode
                {
                    Name = "OrigNode", Type = "ss", Server = "1.1.1.1",
                    Port = 443, Cipher = "aes-256-gcm", Password = "p1"
                }
            ]
        });

        var initialStamp = store.GetStateVersionStamp();
        var initialPort = store.GetSettings().MixedPort;

        // 1. Pause SaveSubscription right before ConfigPath flush; UI-style readers must not block and must see prior state
        using (var hookEntered = new ManualResetEventSlim(false))
        using (var allowPersist = new ManualResetEventSlim(false))
        {
            var savePersistSignaled = false;
            store.BeforePersistIndexHookForTest = () =>
            {
                hookEntered.Set();
                savePersistSignaled = allowPersist.Wait(TimeSpan.FromSeconds(5));
            };
            try
            {
                var saveTask = Task.Run(() => store.SaveSubscription(new HydratedSubscription
                {
                    Id = "sub-1",
                    Name = "Updated Name",
                    Url = "https://example.com/sub1.yaml",
                    Format = "clash",
                    Raw = "proxies:\n  - { name: UpdatedNode, type: ss, server: 2.2.2.2, port: 443, cipher: aes-256-gcm, password: p2 }\n",
                    Nodes =
                    [
                        new ProxyNode
                        {
                            Name = "UpdatedNode", Type = "ss", Server = "2.2.2.2",
                            Port = 443, Cipher = "aes-256-gcm", Password = "p2"
                        }
                    ]
                }));

                Assert.True(hookEntered.Wait(TimeSpan.FromSeconds(5)), "Writer did not reach BeforePersistIndexHookForTest.");

                var subs = store.ListSubscriptions();
                var meta = store.GetSubscriptionMetadata("sub-1");
                var activeId = store.ActiveSubId;
                var settings = store.GetSettings();
                var stamp = store.GetStateVersionStamp();
                var desired = store.CaptureDesiredStateInputs();
                var buildSnap = store.CaptureConfigBuildSnapshot();

                Assert.Equal("Original Name", Assert.Single(subs).Name);
                Assert.Equal("Original Name", meta?.Name);
                Assert.Equal("sub-1", activeId);
                Assert.Equal(initialPort, settings.MixedPort);
                Assert.Equal(initialStamp, stamp);
                Assert.Equal("Original Name", desired.ActiveSubMetadata?.Name);
                Assert.Equal("OrigNode", Assert.Single(buildSnap.ActiveSub!.Nodes).Name);

                Assert.False(saveTask.IsCompleted);
                allowPersist.Set();
                await saveTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(savePersistSignaled, "SaveSubscription timed out waiting for allowPersist signal.");
            }
            finally
            {
                allowPersist.Set();
                store.BeforePersistIndexHookForTest = null;
            }
        }

        Assert.Equal("Updated Name", store.GetSubscriptionMetadata("sub-1")?.Name);
        Assert.True(store.StoreMutationVersion > initialStamp.StoreMutationVersion);

        // 2. Pause UpdateSettings right before ConfigPath flush; readers must not block and must see prior settings
        var stampBeforeSettings = store.GetStateVersionStamp();
        using (var hookEntered = new ManualResetEventSlim(false))
        using (var allowPersist = new ManualResetEventSlim(false))
        {
            var updatePersistSignaled = false;
            store.BeforePersistIndexHookForTest = () =>
            {
                hookEntered.Set();
                updatePersistSignaled = allowPersist.Wait(TimeSpan.FromSeconds(5));
            };
            try
            {
                var updateTask = Task.Run(() => store.UpdateSettings(s => s.MixedPort = 7955));
                Assert.True(hookEntered.Wait(TimeSpan.FromSeconds(5)), "UpdateSettings did not reach BeforePersistIndexHookForTest.");

                var settingsDuring = store.GetSettings();
                var scalarPortDuring = store.CurrentMixedPort;
                var stampDuring = store.GetStateVersionStamp();
                var subsDuring = store.ListSubscriptions();

                Assert.Equal(initialPort, settingsDuring.MixedPort);
                Assert.Equal(initialPort, scalarPortDuring);
                Assert.Equal(stampBeforeSettings, stampDuring);
                Assert.Single(subsDuring);

                Assert.False(updateTask.IsCompleted);
                allowPersist.Set();
                await updateTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(updatePersistSignaled, "UpdateSettings timed out waiting for allowPersist signal.");
            }
            finally
            {
                allowPersist.Set();
                store.BeforePersistIndexHookForTest = null;
            }
        }

        Assert.Equal(7955, store.GetSettings().MixedPort);
        Assert.Equal(7955, store.CurrentMixedPort);

        // 3. Failure injected in BeforePersistIndexHookForTest leaves live state untouched and removes newly staged orphan payloads
        var stampBeforeFault = store.GetStateVersionStamp();
        var secretVerBeforeFault = store.SecretMaterialVersion;
        var cachedIdBeforeFault = store.CachedProfileIdForTest;
        var profileFilesBefore = Directory.GetFiles(store.ProfilesDirectory).Select(Path.GetFileName).Order().ToArray();

        store.BeforePersistIndexHookForTest = () => throw new IOException("Simulated disk flush failure");
        try
        {
            Assert.Throws<IOException>(() => store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-1",
                Name = "Should Not Commit",
                Url = "https://example.com/sub1-fault.yaml",
                Format = "clash",
                Raw = "proxies:\n  - { name: FaultNode, type: ss, server: 3.3.3.3, port: 443, cipher: aes-256-gcm, password: p3 }\n",
                Nodes =
                [
                    new ProxyNode
                    {
                        Name = "FaultNode", Type = "ss", Server = "3.3.3.3",
                        Port = 443, Cipher = "aes-256-gcm", Password = "p3"
                    }
                ]
            }));
        }
        finally
        {
            store.BeforePersistIndexHookForTest = null;
        }

        Assert.Equal(stampBeforeFault, store.GetStateVersionStamp());
        Assert.Equal(secretVerBeforeFault, store.SecretMaterialVersion);
        Assert.Equal(7955, store.CurrentMixedPort);
        Assert.Equal(cachedIdBeforeFault, store.CachedProfileIdForTest);
        Assert.Equal("Updated Name", store.GetSubscriptionMetadata("sub-1")?.Name);
        Assert.Equal("UpdatedNode", Assert.Single(store.GetSubscription("sub-1")!.Nodes).Name);
        var profileFilesAfter = Directory.GetFiles(store.ProfilesDirectory).Select(Path.GetFileName).Order().ToArray();
        Assert.Equal(profileFilesBefore, profileFilesAfter);
    }

    [Fact]
    public void ProfileActivation_GetEffectiveActiveProfile_SkipsCustomRuleSetDiskReads()
    {
        var caseDir = Path.Combine(_tempDir, "profile-snap-no-crs");
        using var ctrl = new DartController(caseDir);
        var store = ctrl.Store;

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-snap",
            Name = "Snap Profile",
            Format = "clash",
            Nodes =
            [
                new ProxyNode { Name = "HK-01", Type = "ss", Server = "hk1.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "pw1" },
                new ProxyNode { Name = "JP-01", Type = "ss", Server = "jp1.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "pw2" }
            ],
            ClashRules = ["DOMAIN-SUFFIX,example.com,PROXY", "MATCH,PROXY"]
        }, makeActiveIfNone: true);

        store.SaveCustomNode(new CustomNodeRecord
        {
            Id = "cn-1",
            Enabled = true,
            Node = new ProxyNode { Name = "Local-VPS", Type = "socks5", Server = "127.0.0.1", Port = 1080 }
        });

        for (var i = 0; i < 3; i++)
        {
            store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = $"crs-{i}",
                Name = $"RuleSet-{i}",
                Url = $"https://rules.example.com/set-{i}.txt",
                Enabled = true,
                Target = "proxy",
                Rules = Enumerable.Range(0, 200).Select(j => $"DOMAIN-SUFFIX,r{i}-{j}.example.org,PROXY").ToList()
            });
        }

        // Warm cache: GetEffectiveActiveProfile reads zero custom rule-set files and pins zero files
        Assert.True(store.HasCachedProfile);
        var readsBefore = store.RemoteRuleSetReadCountForTest;
        int pinnedDuringHydrate = -1;
        store.AfterSnapshotLockBeforeHydrateHookForTest = () => pinnedDuringHydrate = store.PinnedSnapshotFileCount;
        try
        {
            var effective = ctrl.GetEffectiveActiveProfile();
            Assert.NotNull(effective);
            Assert.Equal("sub-snap", effective!.Id);
            Assert.Equal(3, effective.Nodes.Count);
            Assert.Equal("Local-VPS", effective.Nodes[0].Name);
            Assert.Equal(0, pinnedDuringHydrate);
        }
        finally
        {
            store.AfterSnapshotLockBeforeHydrateHookForTest = null;
        }
        Assert.Equal(readsBefore, store.RemoteRuleSetReadCountForTest);

        // Cold cache: hydrates subscription from disk, still reads zero custom rule-set files
        store.TrimMemoryCache();
        Assert.False(store.HasCachedProfile);
        var coldEffective = ctrl.GetEffectiveActiveProfile();
        Assert.NotNull(coldEffective);
        Assert.Equal(3, coldEffective!.Nodes.Count);
        Assert.Equal(readsBefore, store.RemoteRuleSetReadCountForTest);
        Assert.True(store.HasCachedProfile);

        // Full config build snapshot still reads all 3 enabled custom rule-set files
        var fullSnap = store.CaptureConfigBuildSnapshot();
        Assert.Equal(3, fullSnap.EnabledCustomRuleSets.Count);
        Assert.Equal(readsBefore + 3, store.RemoteRuleSetReadCountForTest);
    }

    [Fact]
    public void AppStore_TargetedProjections_AvoidFullSubscriptionCloningAndPreserveIsolation()
    {
        var caseDir = Path.Combine(_tempDir, "targeted-projections");
        var store = new AppStore(caseDir);

        Assert.Empty(store.GetSubscriptionPolicyGroups(null));
        Assert.Empty(store.GetSubscriptionPolicyGroups("   "));
        Assert.Empty(store.GetSubscriptionPolicyGroups("missing"));
        Assert.Equal(0, store.GetSubscriptionRuleCount(null));
        Assert.Equal(0, store.GetSubscriptionRuleCount("missing"));

        var nodes = Enumerable.Range(0, 100)
            .Select(static i => new ProxyNode
            {
                Name = $"Node-{i:D3}",
                Type = "ss",
                Server = $"n{i}.example.com",
                Port = 8388,
                Cipher = "aes-256-gcm",
                Password = $"pw-{i}"
            })
            .ToList();
        var rules = Enumerable.Range(0, 1_000)
            .Select(static i => $"DOMAIN-SUFFIX,rule{i:D4}.example.com,Main")
            .ToList();
        List<PolicyGroup> groups =
        [
            new PolicyGroup { Name = "Main", Type = "select", Members = ["DIRECT", "Node-000", "Node-001"], Default = "Node-000" },
            new PolicyGroup { Name = "Media", Type = "select", Members = ["Main", "Node-002"], Default = "Main" }
        ];

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-proj",
            Name = "Projection Profile",
            Format = "clash",
            Nodes = nodes,
            PolicyGroups = groups,
            ClashRules = rules
        }, makeActiveIfNone: true);

        Assert.True(store.HasCachedProfile);

        // Warm JIT for projection delegates before measuring per-call thread allocations
        _ = store.GetSubscriptionPolicyGroups("sub-proj");
        _ = store.GetSubscriptionRuleCount("sub-proj");
        _ = store.GetSubscription("sub-proj");

        // Warm cache: targeted projections do NOT clone full HydratedSubscription
        var clonesBefore = store.SubscriptionCacheCloneCountForTest;
        var pgAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        var projectedGroups = store.GetSubscriptionPolicyGroups("sub-proj");
        var pgAlloc = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - pgAlloc0);

        var rcAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        var projectedCount = store.GetSubscriptionRuleCount("sub-proj");
        var rcAlloc = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - rcAlloc0);

        Assert.Equal(clonesBefore, store.SubscriptionCacheCloneCountForTest);
        Assert.Equal(2, projectedGroups.Count);
        Assert.Equal("Main", projectedGroups[0].Name);
        Assert.Equal(1_000, projectedCount);

        // Mutating returned PolicyGroups must not mutate the cached profile
        projectedGroups[0].Name = "MUTATED";
        projectedGroups[0].Members.Add("INJECTED");
        projectedGroups.Clear();
        var projectedGroupsAgain = store.GetSubscriptionPolicyGroups("sub-proj");
        Assert.Equal(2, projectedGroupsAgain.Count);
        Assert.Equal("Main", projectedGroupsAgain[0].Name);
        Assert.DoesNotContain("INJECTED", projectedGroupsAgain[0].Members);

        // Compare against GetSubscription full clone
        var fullCloneAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        var fullSub = store.GetSubscription("sub-proj");
        var fullCloneAlloc = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - fullCloneAlloc0);
        Assert.NotNull(fullSub);
        Assert.Equal(clonesBefore + 1, store.SubscriptionCacheCloneCountForTest);
        Assert.True(rcAlloc < 512, $"Expected near-zero allocation for cached GetSubscriptionRuleCount, got {rcAlloc}B.");
        Assert.True(pgAlloc < fullCloneAlloc / 5, $"Expected GetSubscriptionPolicyGroups ({pgAlloc}B) << GetSubscription ({fullCloneAlloc}B).");

        // Cold cache: hydrates from disk and populates cache without extra full-subscription cache clone
        store.TrimMemoryCache();
        Assert.False(store.HasCachedProfile);
        var clonesBeforeCold = store.SubscriptionCacheCloneCountForTest;
        Assert.Equal(1_000, store.GetSubscriptionRuleCount("sub-proj"));
        Assert.True(store.HasCachedProfile);
        Assert.Equal(clonesBeforeCold, store.SubscriptionCacheCloneCountForTest);

        store.TrimMemoryCache();
        Assert.False(store.HasCachedProfile);
        var coldGroups = store.GetSubscriptionPolicyGroups("sub-proj");
        Assert.Equal(2, coldGroups.Count);
        Assert.True(store.HasCachedProfile);
        Assert.Equal(clonesBeforeCold, store.SubscriptionCacheCloneCountForTest);
    }

    [Fact]
    public void DartController_IsLocalNodeTakeoverActive_MatchesEffectiveProfileWithoutCloningOrRuleSetReads()
    {
        var caseDir = Path.Combine(_tempDir, "takeover-parity");
        using var ctrl = new DartController(caseDir);
        var store = ctrl.Store;

        bool LegacyTakeover()
        {
            if (string.IsNullOrWhiteSpace(store.ActiveSubId) || store.GetSettings().UseBuiltinRules)
                return false;
            var p = ctrl.GetEffectiveActiveProfile();
            var sel = store.SelectedNode;
            return p is { ClashRules.Count: > 0 } && !string.IsNullOrWhiteSpace(sel)
                && p.Nodes.Any(n => n != null && !string.IsNullOrEmpty(n.CustomNodeId) && string.Equals(n.Name, sel, StringComparison.Ordinal));
        }

        // 1. Empty profile
        Assert.False(ctrl.IsLocalNodeTakeoverActive());
        Assert.Equal(LegacyTakeover(), ctrl.IsLocalNodeTakeoverActive());

        // 2. Custom-only profile (no active subscription)
        store.SaveCustomNode(new CustomNodeRecord
        {
            Id = "cn-only",
            Enabled = true,
            Node = new ProxyNode { Name = "Home-Socks", Type = "socks5", Server = "127.0.0.1", Port = 1080 }
        });
        store.SelectedNode = "Home-Socks";
        Assert.False(ctrl.IsLocalNodeTakeoverActive());
        Assert.Equal(LegacyTakeover(), ctrl.IsLocalNodeTakeoverActive());

        // 3. Active subscription with 0 Clash rules
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-no-rules",
            Name = "No Rules",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK-01", Type = "ss", Server = "hk1.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }],
            ClashRules = []
        }, makeActiveIfNone: true);
        store.SelectedNode = "Home-Socks";
        Assert.False(ctrl.IsLocalNodeTakeoverActive());
        Assert.Equal(LegacyTakeover(), ctrl.IsLocalNodeTakeoverActive());

        // 4. Active subscription with Clash rules + enabled custom rule set + duplicate-name custom node
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-takeover",
            Name = "Large Ruleset",
            Url = "https://rules.example.com/takeover.txt",
            Enabled = true,
            Target = "proxy",
            Rules = Enumerable.Range(0, 100).Select(i => $"DOMAIN-SUFFIX,t{i}.example.com,PROXY").ToList()
        });
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-rules",
            Name = "With Rules",
            Format = "clash",
            Nodes =
            [
                new ProxyNode { Name = "HK-01", Type = "ss", Server = "hk1.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "pw1" },
                new ProxyNode { Name = "JP-01", Type = "ss", Server = "jp1.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "pw2" }
            ],
            ClashRules = ["DOMAIN-SUFFIX,example.com,PROXY", "MATCH,PROXY"]
        });
        store.ActiveSubId = "sub-rules";
        store.SaveCustomNode(new CustomNodeRecord
        {
            Id = "cn-dup",
            Enabled = true,
            Node = new ProxyNode { Name = "HK-01", Type = "socks5", Server = "127.0.0.1", Port = 1081 }
        });

        // Warm cache
        Assert.NotNull(store.GetSubscription("sub-rules"));

        var testSelections = new[] { "", AppConstants.SmartGroup, AppConstants.AutoGroup, "DIRECT", "HK-01", "JP-01", "Home-Socks", "HK-01 2", "NonExistent" };
        var expectedResults = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            [""] = false,
            [AppConstants.SmartGroup] = false,
            [AppConstants.AutoGroup] = false,
            ["DIRECT"] = false,
            ["HK-01"] = false, // Subscription node keeps "HK-01"; duplicate custom node is renamed to "HK-01 2"
            ["JP-01"] = false,
            ["Home-Socks"] = true,
            ["HK-01 2"] = true,
            ["NonExistent"] = false
        };

        // Verify warm-cache zero rule-set disk reads and zero full-subscription clones
        var ruleReadsBefore = store.RemoteRuleSetReadCountForTest;
        var clonesBefore = store.SubscriptionCacheCloneCountForTest;
        foreach (var sel in testSelections)
        {
            store.SelectedNode = sel;
            Assert.Equal(expectedResults[sel], ctrl.IsLocalNodeTakeoverActive());
        }
        Assert.Equal(ruleReadsBefore, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(clonesBefore, store.SubscriptionCacheCloneCountForTest);

        // Verify built-in rules mode disables takeover with zero reads/clones
        store.UpdateSettings(static s => s.UseBuiltinRules = true);
        store.SelectedNode = "Home-Socks";
        Assert.False(ctrl.IsLocalNodeTakeoverActive());
        store.SelectedNode = "HK-01 2";
        Assert.False(ctrl.IsLocalNodeTakeoverActive());
        Assert.Equal(ruleReadsBefore, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(clonesBefore, store.SubscriptionCacheCloneCountForTest);
        store.UpdateSettings(static s => s.UseBuiltinRules = false);

        // Verify cold cache still matches and performs zero rule-set reads and zero cache clones
        store.TrimMemoryCache();
        Assert.False(store.HasCachedProfile);
        store.SelectedNode = "HK-01 2";
        Assert.True(ctrl.IsLocalNodeTakeoverActive());
        Assert.Equal(ruleReadsBefore, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(clonesBefore, store.SubscriptionCacheCloneCountForTest);

        // Verify parity against legacy BuildEffectiveProfile check across all selections
        foreach (var sel in testSelections)
        {
            store.SelectedNode = sel;
            Assert.Equal(LegacyTakeover(), ctrl.IsLocalNodeTakeoverActive());
        }
    }

    [Fact]
    public void SubscriptionService_ProviderHeaderParsers_HandleRfc5987IntervalsAndWebPageUrls()
    {
        // Content-Disposition: RFC 5987 UTF-8 filename* (preferred over filename), quoted/unquoted, traversal & extension stripping
        Assert.Equal("测试订阅", Dart.Core.Parsers.SubscriptionService.ParseContentDispositionFilename(
            "attachment; filename=\"fallback.yaml\"; filename*=UTF-8''%E6%B5%8B%E8%AF%95%E8%AE%A2%E9%98%85.yaml"));
        Assert.Equal("My Provider", Dart.Core.Parsers.SubscriptionService.ParseContentDispositionFilename(
            "attachment; filename=\"My Provider.yml\""));
        Assert.Equal("Fast; \"Pro\" VPN", Dart.Core.Parsers.SubscriptionService.ParseContentDispositionFilename(
            "attachment; filename=\"Fast; \\\"Pro\\\" VPN.conf\""));
        Assert.Equal("evil", Dart.Core.Parsers.SubscriptionService.ParseContentDispositionFilename(
            "attachment; filename=\"../../etc/evil.txt\""));
        Assert.Equal("sub", Dart.Core.Parsers.SubscriptionService.ParseContentDispositionFilename(
            "attachment; filename*=UTF-8''..%2F..%2Fsub.yaml"));
        Assert.Equal("win-sub", Dart.Core.Parsers.SubscriptionService.ParseContentDispositionFilename(
            "attachment; filename=\"C:\\temp\\win-sub.YAML\""));
        Assert.Equal("Fallback", Dart.Core.Parsers.SubscriptionService.ParseContentDispositionFilename(
            "attachment; filename*=UTF-8''; filename=\"Fallback.yaml\""));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseContentDispositionFilename(null));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseContentDispositionFilename("   "));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseContentDispositionFilename("attachment; filename=\".yaml\""));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseContentDispositionFilename("attachment; filename=\"..\""));

        // profile-update-interval: hours to minutes, clamping to MaxAutoUpdateMins, rejecting invalid values
        Assert.Equal(1440, Dart.Core.Parsers.SubscriptionService.ParseProfileUpdateIntervalMinutes("24"));
        Assert.Equal(30, Dart.Core.Parsers.SubscriptionService.ParseProfileUpdateIntervalMinutes("0.5"));
        Assert.Equal(AppStore.MaxAutoUpdateMins, Dart.Core.Parsers.SubscriptionService.ParseProfileUpdateIntervalMinutes("999999"));
        Assert.Equal(AppStore.MaxAutoUpdateMins, Dart.Core.Parsers.SubscriptionService.ParseProfileUpdateIntervalMinutes("1e30"));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseProfileUpdateIntervalMinutes(null));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseProfileUpdateIntervalMinutes("0"));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseProfileUpdateIntervalMinutes("-12"));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseProfileUpdateIntervalMinutes("NaN"));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseProfileUpdateIntervalMinutes("Infinity"));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseProfileUpdateIntervalMinutes("daily"));

        // profile-web-page-url: allow only absolute http/https URLs
        Assert.Equal("https://provider.example.com/user",
            Dart.Core.Parsers.SubscriptionService.ParseProfileWebPageUrl("  https://provider.example.com/user  "));
        Assert.Equal("http://provider.example.com/billing?id=1",
            Dart.Core.Parsers.SubscriptionService.ParseProfileWebPageUrl("http://provider.example.com/billing?id=1"));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseProfileWebPageUrl("javascript:alert(1)"));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseProfileWebPageUrl("file:///C:/Windows/System32/calc.exe"));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseProfileWebPageUrl("ftp://provider.example.com/file"));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseProfileWebPageUrl("/relative/path"));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseProfileWebPageUrl(""));
        Assert.Null(Dart.Core.Parsers.SubscriptionService.ParseProfileWebPageUrl(null));
    }

    [Fact]
    public async Task SubscriptionNodeService_ProviderHeaders_AutoNameIntervalAndWebPagePersistence()
    {
        const string yamlV1 = """
            proxies:
              - name: HK-01
                type: socks5
                server: 127.0.0.1
                port: 1080
            """;
        const string yamlV2 = """
            proxies:
              - name: JP-02
                type: socks5
                server: 127.0.0.1
                port: 1081
            """;

        string currentHeaders =
            "Content-Disposition: attachment; filename=\"fallback.yaml\"; filename*=UTF-8''%E4%BA%91%E6%9C%8D%E5%8A%A1.yaml\r\n" +
            "profile-update-interval: 12\r\n" +
            "profile-web-page-url: https://provider.example.com/home\r\n" +
            "subscription-userinfo: upload=10; download=20; total=100; expire=1800000000\r\n";
        string currentBody = yamlV1;

        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(10_000);
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                System.Net.Sockets.TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                using (client)
                using (var stream = client.GetStream())
                {
                    var reqBuf = new byte[4096];
                    var totalRead = 0;
                    while (totalRead < reqBuf.Length)
                    {
                        var n = await stream.ReadAsync(reqBuf.AsMemory(totalRead), serverCts.Token);
                        if (n <= 0) break;
                        totalRead += n;
                        if (System.Text.Encoding.ASCII.GetString(reqBuf, 0, totalRead).Contains("\r\n\r\n", StringComparison.Ordinal))
                            break;
                    }
                    var bodyBytes = System.Text.Encoding.UTF8.GetBytes(currentBody);
                    var header = $"HTTP/1.1 200 OK\r\nContent-Type: text/yaml; charset=utf-8\r\n{currentHeaders}Content-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(header), serverCts.Token);
                    await stream.WriteAsync(bodyBytes, serverCts.Token);
                    await stream.FlushAsync(serverCts.Token);
                    try { client.Client.Shutdown(System.Net.Sockets.SocketShutdown.Send); } catch { }
                    try { while (await stream.ReadAsync(reqBuf, serverCts.Token) > 0) { } } catch { }
                }
            }
        });

        var tempRoot = Path.Combine(_tempDir, $"provider-headers-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var ctrl = new DartController(tempRoot);
            var url = $"http://127.0.0.1:{port}/sub";

            // 1. Blank customName uses Content-Disposition filename*, initializes AutoUpdateMinutes and WebPageUrl
            var autoNamed = await ctrl.AddSubscriptionAsync("   ", url);
            Assert.Equal("云服务", autoNamed.Name);
            Assert.Equal(720, autoNamed.AutoUpdateMinutes);
            Assert.Equal("https://provider.example.com/home", autoNamed.WebPageUrl);
            Assert.Equal(100, autoNamed.UserInfo?.Total);

            // 2. Explicit customName wins over Content-Disposition
            var customNamed = await ctrl.AddSubscriptionAsync("My Custom Sub", url);
            Assert.Equal("My Custom Sub", customNamed.Name);
            Assert.Equal(720, customNamed.AutoUpdateMinutes);
            Assert.Equal("https://provider.example.com/home", customNamed.WebPageUrl);

            // 3. Refresh updates WebPageUrl when present, without overwriting user-edited Name or AutoUpdateMinutes
            await ctrl.UpdateSubscriptionMetadataAsync(autoNamed.Id, "Renamed By User", url, 90, false);
            currentHeaders =
                "Content-Disposition: attachment; filename=\"OtherName.yaml\"\r\n" +
                "profile-update-interval: 48\r\n" +
                "profile-web-page-url: https://provider.example.com/billing\r\n";
            currentBody = yamlV2;
            await ctrl.RefreshSubscriptionAsync(autoNamed.Id);

            var afterRefresh1 = ctrl.Store.GetSubscriptionMetadata(autoNamed.Id);
            Assert.NotNull(afterRefresh1);
            Assert.Equal("Renamed By User", afterRefresh1!.Name);
            Assert.Equal(90, afterRefresh1.AutoUpdateMinutes);
            Assert.Equal("https://provider.example.com/billing", afterRefresh1.WebPageUrl);

            // 4. Refresh omitting profile-web-page-url preserves existing WebPageUrl
            currentHeaders = "profile-web-page-url: javascript:alert(1)\r\n";
            currentBody = yamlV1;
            await ctrl.RefreshSubscriptionAsync(autoNamed.Id);

            var afterRefresh2 = ctrl.Store.GetSubscriptionMetadata(autoNamed.Id);
            Assert.NotNull(afterRefresh2);
            Assert.Equal("https://provider.example.com/billing", afterRefresh2!.WebPageUrl);

            // 5. Persistence across AppStore reload
            var reloaded = new AppStore(tempRoot);
            Assert.Equal("https://provider.example.com/billing", reloaded.GetSubscriptionMetadata(autoNamed.Id)?.WebPageUrl);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task UpdateSubscriptionMetadataAsync_UrlChangeClearsPreferredUserAgent_AndOmitsNullInJson()
    {
        var tempRoot = Path.Combine(_tempDir, $"pref-ua-meta-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        using var ctrl = new DartController(tempRoot);

        var saved = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-pref-ua",
            Name = "Initial",
            Url = "https://example.com/sub-v1",
            Format = "links",
            PreferredUserAgent = "mihomo/1.19.10",
            Nodes = [new ProxyNode { Name = "N1", Type = "ss", Server = "1.2.3.4", Port = 443 }],
            Raw = "ss://YWVzLTI1Ni1nY206cGFzc3dvcmQ=@1.2.3.4:443#N1"
        });

        Assert.Equal("mihomo/1.19.10", saved.PreferredUserAgent);
        Assert.True(ctrl.Store.TryBeginSubscriptionRefresh(saved.Id, 1_700_000_000_000L, out var ticket));
        Assert.Equal("mihomo/1.19.10", ticket.PreferredUserAgent);
        Assert.Equal("links", ticket.Format);

        var indexPath = ctrl.Store.ConfigPath;
        Assert.Contains("\"preferredUserAgent\": \"mihomo/1.19.10\"", await File.ReadAllTextAsync(indexPath));

        // Non-URL metadata update preserves PreferredUserAgent.
        await ctrl.UpdateSubscriptionMetadataAsync(saved.Id, "Renamed", "https://example.com/sub-v1", 60, true);
        Assert.Equal("mihomo/1.19.10", ctrl.Store.GetSubscriptionMetadata(saved.Id)?.PreferredUserAgent);

        // Changing the URL clears PreferredUserAgent and omits it from persisted JSON.
        await ctrl.UpdateSubscriptionMetadataAsync(saved.Id, "Renamed", "https://example.com/sub-v2", 60, true);
        Assert.Null(ctrl.Store.GetSubscriptionMetadata(saved.Id)?.PreferredUserAgent);
        Assert.DoesNotContain("preferredUserAgent", await File.ReadAllTextAsync(indexPath));

        // Unknown/sensitive user agent values are rejected and never persisted.
        Assert.Null(Dart.Core.Parsers.SubscriptionService.NormalizeKnownUserAgent("SecretTokenUA/1.0 token=abc"));
        var sanitized = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-unknown-ua",
            Name = "UnknownUA",
            Url = "https://example.com/sub-v3",
            Format = "links",
            PreferredUserAgent = "SecretTokenUA/1.0 token=abc",
            Nodes = [new ProxyNode { Name = "N2", Type = "ss", Server = "1.2.3.5", Port = 443 }],
            Raw = "ss://YWVzLTI1Ni1nY206cGFzc3dvcmQ=@1.2.3.5:443#N2"
        });
        Assert.Null(sanitized.PreferredUserAgent);
    }

    private sealed class MutableTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    [Fact]
    public void AppStore_ListSubscriptions_InvokesCanRollbackPredicateOutsideStoreLock()
    {
        var dir = Path.Combine(_tempDir, "list-subs-unlocked-predicate");
        var store = new AppStore(dir);
        for (var i = 0; i < 5; i++)
        {
            store.SaveSubscription(new HydratedSubscription
            {
                Id = $"sub-{i}",
                Name = $"Sub {i}",
                Nodes = [new ProxyNode { Name = $"N-{i}", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }],
                Raw = $"raw-{i}"
            });
        }

        var invokedIds = new List<string>();
        var list = store.ListSubscriptions(id =>
        {
            invokedIds.Add(id);
            // System.Threading.Lock is re-entrant on the same thread, so acquire AppStore._gate on a
            // separate thread inside the predicate: this deadlocks if ListSubscriptions holds _gate.
            var crossThreadRead = Task.Run(() =>
            {
                _ = store.GetSettings();
                return store.ListSubscriptions().Count;
            });
            Assert.True(crossThreadRead.Wait(TimeSpan.FromSeconds(5)),
                "AppStore.ListSubscriptions must release AppStore._gate before invoking canRollbackPredicate.");
            Assert.Equal(5, crossThreadRead.Result);
            return id is "sub-1" or "sub-3";
        });

        Assert.Equal(5, list.Count);
        Assert.Equal(5, invokedIds.Count);
        Assert.Equal(["sub-1", "sub-3"], list.Where(static s => s.CanRollback).Select(static s => s.Id).ToArray());
    }

    [Fact]
    public void ProfileHistoryStore_InMemoryIndex_TracksSaveRemovePruneReloadExpirationAndMissingFile()
    {
        var dir = Path.Combine(_tempDir, "history-in-memory-index");
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var history = new ProfileHistoryStore(dir, clock);

        static HydratedSubscription MakeSub(string id, string nodeName) => new()
        {
            Id = id,
            Name = $"Sub {id}",
            Nodes = [new ProxyNode { Name = nodeName, Type = "trojan", Server = "a.example.com", Port = 443, Password = "pw" }],
            Raw = $"raw-{id}"
        };

        Assert.False(history.Has(null));
        Assert.False(history.Has(""));
        Assert.False(history.Has("p1"));

        // Save updates in-memory index
        history.Save(MakeSub("p1", "Node-1"));
        history.Save(MakeSub("p2", "Node-2"));
        history.Save(MakeSub("p3", "Node-3"));
        Assert.True(history.Has("p1"));
        Assert.True(history.Has("p2"));
        Assert.True(history.Has("p3"));

        // Remove updates in-memory index and deletes file
        history.Remove("p3");
        Assert.False(history.Has("p3"));
        Assert.Null(history.Load("p3"));

        // Reload from disk populates index immediately
        var reloaded = new ProfileHistoryStore(dir, clock);
        Assert.True(reloaded.Has("p1"));
        Assert.True(reloaded.Has("p2"));
        Assert.False(reloaded.Has("p3"));

        // External file removal: warm Has() serves from in-memory index (zero disk stat),
        // while Load() detects missing file and evicts stale index entry.
        var p2Path = Path.Combine(reloaded.DirectoryPath, $"{FileUtils.Sha256Hex("p2")[..32]}.json.gz");
        Assert.True(File.Exists(p2Path));
        File.Delete(p2Path);
        Assert.True(reloaded.Has("p2"));
        Assert.Null(reloaded.Load("p2"));
        Assert.False(reloaded.Has("p2"));

        // Expiration past MaxAgeMs is evaluated in memory by Has() without deleting the file;
        // Prune() deletes the expired file on disk.
        var p1Path = Path.Combine(reloaded.DirectoryPath, $"{FileUtils.Sha256Hex("p1")[..32]}.json.gz");
        Assert.True(File.Exists(p1Path));
        clock.Advance(TimeSpan.FromMilliseconds(ProfileHistoryStore.MaxAgeMs) + TimeSpan.FromMinutes(1));
        Assert.False(reloaded.Has("p1"));
        Assert.True(File.Exists(p1Path));

        reloaded.Prune();
        Assert.False(File.Exists(p1Path));
        Assert.False(reloaded.Has("p1"));
    }

    [Fact]
    public async Task ProfileHistoryStore_Has_DoesNotBlockOnHeldGate()
    {
        var dir = Path.Combine(_tempDir, "history-has-lockfree");
        var history = new ProfileHistoryStore(dir);
        history.Save(new HydratedSubscription
        {
            Id = "p-lockfree",
            Name = "LockFree",
            Nodes = [new ProxyNode { Name = "Node-1", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }],
            Raw = "raw"
        });

        var gateEntered = new ManualResetEventSlim(false);
        var releaseGate = new ManualResetEventSlim(false);
        var holderTask = Task.Run(() =>
        {
            history.RunUnderGateForTest(() =>
            {
                gateEntered.Set();
                releaseGate.Wait(TimeSpan.FromSeconds(10));
            });
        });

        try
        {
            Assert.True(gateEntered.Wait(TimeSpan.FromSeconds(5)));
            var hasTask = Task.Run(() => (Present: history.Has("p-lockfree"), Missing: history.Has("missing")));
            var result = await hasTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(result.Present);
            Assert.False(result.Missing);
        }
        finally
        {
            releaseGate.Set();
            await holderTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task FileUtils_WriteAtomicAsync_StreamsUtf8_SupportsFlushFlag_AndReplaceFileAsyncRetriesWithoutBlocking()
    {
        var dir = Path.Combine(_tempDir, "fileutils-async-atomic");
        Directory.CreateDirectory(dir);

        // 1. Streamed UTF-8 round-trip with multi-byte CJK, emoji surrogate pairs, empty string, and >128 KiB payload
        var sb = new StringBuilder(220_000);
        for (var i = 0; i < 3000; i++)
        {
            sb.Append("🇭🇰 香港-Node-").Append(i).Append(" 🚀 proxy=vless://example.com:443\n");
        }
        var largeUtf8 = sb.ToString();

        var syncPath = Path.Combine(dir, "sync.yaml");
        var asyncPath = Path.Combine(dir, "async.yaml");
        var emptyPath = Path.Combine(dir, "empty.yaml");

        FileUtils.WriteTextAtomic(syncPath, largeUtf8, flushToDisk: false);
        await FileUtils.WriteTextAtomicAsync(asyncPath, largeUtf8, flushToDisk: false);
        await FileUtils.WriteTextAtomicAsync(emptyPath, "", flushToDisk: true);

        Assert.Equal(largeUtf8, await File.ReadAllTextAsync(syncPath, Encoding.UTF8));
        Assert.Equal(largeUtf8, await File.ReadAllTextAsync(asyncPath, Encoding.UTF8));
        Assert.Equal("", await File.ReadAllTextAsync(emptyPath, Encoding.UTF8));
        Assert.DoesNotContain(Directory.GetFiles(dir), static f => f.Contains(".tmp-", StringComparison.Ordinal));

        // 2. WriteBytesAtomicAsync and WriteStreamAtomicAsync
        var bytesPath = Path.Combine(dir, "payload.bin");
        var payload = Encoding.UTF8.GetBytes("atomic-bytes-payload-12345");
        await FileUtils.WriteBytesAtomicAsync(bytesPath, payload, flushToDisk: false);
        Assert.Equal(payload, await File.ReadAllBytesAsync(bytesPath));

        var streamPath = Path.Combine(dir, "stream.bin");
        await FileUtils.WriteStreamAtomicAsync(streamPath, async (s, ct) =>
        {
            await s.WriteAsync(payload, ct);
        }, flushToDisk: true);
        Assert.Equal(payload, await File.ReadAllBytesAsync(streamPath));

        // 3. ReplaceFileCoreAsync retries transient IOException/UnauthorizedAccessException without blocking caller thread
        var srcPath = Path.Combine(dir, "move-src.txt");
        var dstPath = Path.Combine(dir, "move-dst.txt");
        await File.WriteAllTextAsync(srcPath, "moved-content");

        var attempts = 0;
        var sw = Stopwatch.StartNew();
        var moveTask = FileUtils.ReplaceFileCoreAsync(srcPath, dstPath, (s, d) =>
        {
            var n = Interlocked.Increment(ref attempts);
            if (n == 1)
            {
                throw new IOException("Simulated antivirus lock");
            }
            if (n == 2)
            {
                throw new UnauthorizedAccessException("Simulated transient sharing violation");
            }
            File.Move(s, d, overwrite: true);
        });
        // Returned before retry delays (30ms + 60ms = 90ms) elapsed -> non-blocking async Task.Delay
        Assert.False(moveTask.IsCompleted);
        await moveTask;
        sw.Stop();
        Assert.Equal(3, attempts);
        Assert.Equal("moved-content", await File.ReadAllTextAsync(dstPath));
        Assert.True(sw.ElapsedMilliseconds >= 60, $"Expected exponential backoff delay, got {sw.ElapsedMilliseconds}ms");

        // 4. ReplaceFileCoreAsync respects CancellationToken during backoff
        var cancelSrc = Path.Combine(dir, "cancel-src.txt");
        var cancelDst = Path.Combine(dir, "cancel-dst.txt");
        await File.WriteAllTextAsync(cancelSrc, "cancel-content");
        using var cts = new CancellationTokenSource(20);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await FileUtils.ReplaceFileCoreAsync(cancelSrc, cancelDst, (_, _) => throw new IOException("Always locked"), cts.Token));
    }

    [Fact]
    public async Task ProfileHistoryStore_SaveAndSaveAsync_CompressOutsideGate_AllowConcurrentLoadAndRemove()
    {
        var dir = Path.Combine(_tempDir, "history-narrow-lock");
        var history = new ProfileHistoryStore(dir);

        static HydratedSubscription MakeSub(string id, string nodeName) => new()
        {
            Id = id,
            Name = $"Sub {id}",
            Nodes = [new ProxyNode { Name = nodeName, Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }],
            Raw = $"raw-{id}-{new string('x', 4096)}"
        };

        await history.SaveAsync(MakeSub("profile-b", "Node-B"));
        await history.SaveAsync(MakeSub("profile-c", "Node-C"));

        // Verify SaveAsync executes compression outside _gate so Load(B) and Remove(C) do not block
        var compressEntered = new ManualResetEventSlim(false);
        var releaseCompress = new ManualResetEventSlim(false);
        history.DuringCompressForTest = id =>
        {
            if (id == "profile-a")
            {
                compressEntered.Set();
                releaseCompress.Wait(TimeSpan.FromSeconds(10));
            }
        };

        var saveAsyncTask = Task.Run(() => history.SaveAsync(MakeSub("profile-a", "Node-A")));
        try
        {
            Assert.True(compressEntered.Wait(TimeSpan.FromSeconds(5)));

            var loadedB = await Task.Run(() => history.Load("profile-b")).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.NotNull(loadedB);
            Assert.Equal("profile-b", loadedB!.Id);

            await Task.Run(() => history.Remove("profile-c")).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(history.Has("profile-c"));
        }
        finally
        {
            releaseCompress.Set();
            await saveAsyncTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(history.Has("profile-a"));
        Assert.Equal("profile-a", history.Load("profile-a")?.Id);

        // Verify synchronous Save also executes compression outside _gate
        await history.SaveAsync(MakeSub("profile-d", "Node-D"));
        compressEntered.Reset();
        releaseCompress.Reset();
        var saveSyncTask = Task.Run(() => history.Save(MakeSub("profile-a", "Node-A-Sync")));
        try
        {
            Assert.True(compressEntered.Wait(TimeSpan.FromSeconds(5)));

            var loadedB2 = await Task.Run(() => history.Load("profile-b")).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.NotNull(loadedB2);
            await Task.Run(() => history.Remove("profile-d")).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(history.Has("profile-d"));
        }
        finally
        {
            releaseCompress.Set();
            history.DuringCompressForTest = null;
            await saveSyncTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal("Node-A-Sync", Assert.Single(history.Load("profile-a")!.Nodes).Name);
    }

    private sealed class RecordingMutationHost : IMutationServiceHost
    {
        private long _nextTxId;
        public bool IsEnglish => true;
        public List<(long TxId, string Operation, string? ResourceId)> Begins { get; } = [];
        public List<(long TxId, string Operation, OperationResultStatus Status, long ElapsedMs, string? Detail)> Ends { get; } = [];
        public List<string> Events { get; } = [];

        public void Reset()
        {
            Begins.Clear();
            Ends.Clear();
            Events.Clear();
        }

        public void MarkSavedPendingStartIfStopped() => Events.Add("MarkSavedPendingStartIfStopped");
        public void RefreshRecoverySummary() => Events.Add("RefreshRecoverySummary");
        public void RaiseStateChanged() => Events.Add("RaiseStateChanged");
        public void Log(string message) => Events.Add($"Log:{message}");

        public long BeginTxLog(string operation, string? resourceId = null)
        {
            var txId = Interlocked.Increment(ref _nextTxId);
            Begins.Add((txId, operation, resourceId));
            Events.Add($"BeginTxLog:{operation}:{resourceId}");
            return txId;
        }

        public void EndTxLog(long txId, string operation, OperationResultStatus status, long elapsedMs, string? detail = null)
        {
            Ends.Add((txId, operation, status, elapsedMs, detail));
            Events.Add($"EndTxLog:{operation}:{status}");
        }
    }

    private sealed class RefreshHelperProbeService(IMutationServiceHost host) : MutationServiceBase(host)
    {
        public static void InvokeThrowRefreshCommitFailure(
            RefreshCommitStatus status, string entityLabel, string lane, CancellationToken ct) =>
            ThrowRefreshCommitFailure(status, entityLabel, lane, ct);

        public Task<T> InvokeRunRefreshWithTxLogAsync<T>(string operation, string resourceId, Func<Task<T>> work) =>
            RunRefreshWithTxLogAsync(operation, resourceId, work);
    }

    [Fact]
    public void MutationServiceBase_ThrowRefreshCommitFailure_MapsEveryStatusWithExactMessage()
    {
        using var cts = new CancellationTokenSource();
        var ct = cts.Token;

        foreach (var (entityLabel, lane) in new[] { ("Rule-set", "remote-ruleset-refresh"), ("Subscription", "subscription-refresh") })
        {
            var deletedEx = Assert.Throws<KeyNotFoundException>(() =>
                RefreshHelperProbeService.InvokeThrowRefreshCommitFailure(RefreshCommitStatus.Deleted, entityLabel, lane, ct));
            Assert.Equal($"{entityLabel} was deleted or replaced during update.", deletedEx.Message);

            var replacedEx = Assert.Throws<KeyNotFoundException>(() =>
                RefreshHelperProbeService.InvokeThrowRefreshCommitFailure(RefreshCommitStatus.Replaced, entityLabel, lane, ct));
            Assert.Equal($"{entityLabel} was deleted or replaced during update.", replacedEx.Message);

            var sourceChangedEx = Assert.Throws<OperationSupersededException>(() =>
                RefreshHelperProbeService.InvokeThrowRefreshCommitFailure(RefreshCommitStatus.SourceChanged, entityLabel, lane, ct));
            Assert.Equal($"Operation on lane '{lane}' was superseded by a newer request.", sourceChangedEx.Message);
            Assert.Equal(ct, sourceChangedEx.CancellationToken);

            var supersededEx = Assert.Throws<OperationSupersededException>(() =>
                RefreshHelperProbeService.InvokeThrowRefreshCommitFailure(RefreshCommitStatus.ContentSuperseded, entityLabel, lane, ct));
            Assert.Equal($"Operation on lane '{lane}' was superseded by a newer request.", supersededEx.Message);
            Assert.Equal(ct, supersededEx.CancellationToken);

            var committedEx = Assert.Throws<InvalidOperationException>(() =>
                RefreshHelperProbeService.InvokeThrowRefreshCommitFailure(RefreshCommitStatus.Committed, entityLabel, lane, ct));
            Assert.Equal($"{entityLabel} refresh commit failed ({RefreshCommitStatus.Committed}).", committedEx.Message);

            const RefreshCommitStatus unknownStatus = (RefreshCommitStatus)99;
            var unknownEx = Assert.Throws<InvalidOperationException>(() =>
                RefreshHelperProbeService.InvokeThrowRefreshCommitFailure(unknownStatus, entityLabel, lane, ct));
            Assert.Equal($"{entityLabel} refresh commit failed ({unknownStatus}).", unknownEx.Message);
        }
    }

    [Fact]
    public async Task RuleService_RefreshRemoteRuleSet_LogsEveryTxOutcome_MapsCommitFailures_AndOrdersFinally()
    {
        var dir = Path.Combine(_tempDir, "rulesvc-refresh-helpers");
        var store = new AppStore(dir);
        var host = new RecordingMutationHost();
        var activeOrIntended = false;
        Func<string, string, int, CancellationToken, Task<List<string>>>? fetchRuleSet = null;
        Func<CancellationToken, Task>? restartCore = null;
        Func<Exception, string, Task>? recoverCore = null;

        var svc = new RuleService(store, new RuleServiceHooks
        {
            Host = host,
            IsActiveOrIntended = () => activeOrIntended,
            RestartCoreIfRunningAsync = ct => restartCore != null ? restartCore(ct) : Task.CompletedTask,
            RecoverRunningCoreAfterRollbackAsync = (ex, label) => recoverCore != null ? recoverCore(ex, label) : Task.CompletedTask,
            TrimIfDeepSleep = compact => host.Events.Add($"TrimIfDeepSleep:{compact}"),
            FetchRemoteRuleSetAsync = (url, target, port, ct) => fetchRuleSet!(url, target, port, ct)
        });

        // 1. Blank id throws before BeginTxLog / TrimIfDeepSleep
        foreach (var blankId in new[] { "", "   " })
        {
            host.Reset();
            var blankEx = await Assert.ThrowsAsync<KeyNotFoundException>(() => svc.RefreshRemoteRuleSetAsync(blankId));
            Assert.Equal("Rule-set not found.", blankEx.Message);
            Assert.Empty(host.Begins);
            Assert.Empty(host.Ends);
            Assert.Empty(host.Events);
        }

        // 2. Succeeded + EndTxLog runs before TrimIfDeepSleep
        var crs = store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-tx-test", Name = "Remote Rules", Url = "https://rules.example/v1.txt",
            Target = "direct", Enabled = true, Rules = ["DOMAIN-SUFFIX,old.example,DIRECT"]
        });
        host.Reset();
        fetchRuleSet = (_, _, _, _) => Task.FromResult<List<string>>(["DOMAIN-SUFFIX,new.example,DIRECT"]);
        await svc.RefreshRemoteRuleSetAsync(crs.Id);

        var okBegin = Assert.Single(host.Begins);
        var okEnd = Assert.Single(host.Ends);
        Assert.Equal("RefreshRemoteRuleSet", okBegin.Operation);
        Assert.Equal(crs.Id, okBegin.ResourceId);
        Assert.Equal(okBegin.TxId, okEnd.TxId);
        Assert.Equal("RefreshRemoteRuleSet", okEnd.Operation);
        Assert.Equal(OperationResultStatus.Succeeded, okEnd.Status);
        Assert.Null(okEnd.Detail);
        Assert.True(host.Events.IndexOf("EndTxLog:RefreshRemoteRuleSet:Succeeded") < host.Events.IndexOf("TrimIfDeepSleep:True"));

        // 3. SourceChanged -> OperationSupersededException + Superseded tx log
        host.Reset();
        fetchRuleSet = (_, _, _, _) =>
        {
            var cur = store.GetCustomRuleSet(crs.Id)!;
            cur.Url = "https://rules.example/v2.txt";
            store.SaveCustomRuleSet(cur);
            return Task.FromResult<List<string>>(["DOMAIN-SUFFIX,stale-source.example,DIRECT"]);
        };
        var srcEx = await Assert.ThrowsAsync<OperationSupersededException>(() => svc.RefreshRemoteRuleSetAsync(crs.Id));
        Assert.Equal("Operation on lane 'remote-ruleset-refresh' was superseded by a newer request.", srcEx.Message);
        var srcEnd = Assert.Single(host.Ends);
        Assert.Equal(OperationResultStatus.Superseded, srcEnd.Status);
        Assert.Equal(srcEx.Message, srcEnd.Detail);

        // 4. ContentSuperseded -> OperationSupersededException + Superseded tx log
        host.Reset();
        fetchRuleSet = (_, _, _, _) =>
        {
            var cur = store.GetCustomRuleSet(crs.Id)!;
            cur.Rules = ["DOMAIN-SUFFIX,concurrent-content.example,DIRECT"];
            store.SaveCustomRuleSet(cur);
            return Task.FromResult<List<string>>(["DOMAIN-SUFFIX,stale-content.example,DIRECT"]);
        };
        var contentEx = await Assert.ThrowsAsync<OperationSupersededException>(() => svc.RefreshRemoteRuleSetAsync(crs.Id));
        Assert.Equal("Operation on lane 'remote-ruleset-refresh' was superseded by a newer request.", contentEx.Message);
        var contentEnd = Assert.Single(host.Ends);
        Assert.Equal(OperationResultStatus.Superseded, contentEnd.Status);
        Assert.Equal(contentEx.Message, contentEnd.Detail);

        // 5. Replaced -> KeyNotFoundException + FailedWithoutChange tx log
        host.Reset();
        fetchRuleSet = (_, _, _, _) =>
        {
            Assert.True(store.RemoveCustomRuleSet(crs.Id));
            store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = crs.Id, Name = "Replaced Rules", Url = "https://rules.example/v2.txt",
                Target = "direct", Enabled = true, Rules = ["DOMAIN-SUFFIX,replaced.example,DIRECT"]
            });
            return Task.FromResult<List<string>>(["DOMAIN-SUFFIX,stale-replaced.example,DIRECT"]);
        };
        var replacedEx = await Assert.ThrowsAsync<KeyNotFoundException>(() => svc.RefreshRemoteRuleSetAsync(crs.Id));
        Assert.Equal("Rule-set was deleted or replaced during update.", replacedEx.Message);
        var replacedEnd = Assert.Single(host.Ends);
        Assert.Equal(OperationResultStatus.FailedWithoutChange, replacedEnd.Status);
        Assert.Equal(replacedEx.Message, replacedEnd.Detail);

        // 6. Deleted -> KeyNotFoundException + FailedWithoutChange tx log
        host.Reset();
        fetchRuleSet = (_, _, _, _) =>
        {
            Assert.True(store.RemoveCustomRuleSet(crs.Id));
            return Task.FromResult<List<string>>(["DOMAIN-SUFFIX,stale-deleted.example,DIRECT"]);
        };
        var deletedEx = await Assert.ThrowsAsync<KeyNotFoundException>(() => svc.RefreshRemoteRuleSetAsync(crs.Id));
        Assert.Equal("Rule-set was deleted or replaced during update.", deletedEx.Message);
        var deletedEnd = Assert.Single(host.Ends);
        Assert.Equal(OperationResultStatus.FailedWithoutChange, deletedEnd.Status);
        Assert.Equal(deletedEx.Message, deletedEnd.Detail);

        // Re-create rule-set for remaining tx-log outcome checks
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = crs.Id, Name = "Remote Rules", Url = "https://rules.example/v3.txt",
            Target = "direct", Enabled = true, Rules = ["DOMAIN-SUFFIX,base.example,DIRECT"]
        });

        // 7. Cancelled -> OperationCanceledException + Cancelled tx log (not Superseded)
        host.Reset();
        using var callerCts = new CancellationTokenSource();
        fetchRuleSet = async (_, _, _, ct) =>
        {
            callerCts.Cancel();
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return ["DOMAIN-SUFFIX,never.example,DIRECT"];
        };
        var cancelEx = await Assert.ThrowsAsync<TaskCanceledException>(() => svc.RefreshRemoteRuleSetAsync(crs.Id, callerCts.Token));
        Assert.IsNotType<OperationSupersededException>(cancelEx);
        var cancelEnd = Assert.Single(host.Ends);
        Assert.Equal(OperationResultStatus.Cancelled, cancelEnd.Status);
        Assert.Equal(cancelEx.Message, cancelEnd.Detail);

        // 8. Generic exception -> FailedWithoutChange tx log
        host.Reset();
        fetchRuleSet = (_, _, _, _) => Task.FromException<List<string>>(new InvalidOperationException("crs fetch boom"));
        var failEx = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.RefreshRemoteRuleSetAsync(crs.Id));
        Assert.Equal("crs fetch boom", failEx.Message);
        var failEnd = Assert.Single(host.Ends);
        Assert.Equal(OperationResultStatus.FailedWithoutChange, failEnd.Status);
        Assert.Equal("crs fetch boom", failEnd.Detail);

        // 9. OperationRecoveryException -> preserves ore.Status + EndTxLog before TrimIfDeepSleep
        host.Reset();
        activeOrIntended = true;
        fetchRuleSet = (_, _, _, _) => Task.FromResult<List<string>>(["DOMAIN-SUFFIX,apply-fail.example,DIRECT"]);
        restartCore = _ => Task.FromException(new InvalidOperationException("apply boom"));
        recoverCore = (primaryEx, _) => Task.FromException(new OperationRecoveryException(
            "recovery failed", OperationResultStatus.FailedWithRecoveryRequired, primaryEx, new InvalidOperationException("rec boom")));
        var recEx = await Assert.ThrowsAsync<OperationRecoveryException>(() => svc.RefreshRemoteRuleSetAsync(crs.Id));
        Assert.Equal(OperationResultStatus.FailedWithRecoveryRequired, recEx.Status);
        var recEnd = Assert.Single(host.Ends);
        Assert.Equal(OperationResultStatus.FailedWithRecoveryRequired, recEnd.Status);
        Assert.Equal("recovery failed", recEnd.Detail);
        Assert.True(host.Events.IndexOf("EndTxLog:RefreshRemoteRuleSet:FailedWithRecoveryRequired") < host.Events.IndexOf("TrimIfDeepSleep:True"));
    }

    [Fact]
    public async Task SubscriptionNodeService_RefreshSubscription_LogsEveryTxOutcome_MapsCommitFailures_AndOrdersFinally()
    {
        var dir = Path.Combine(_tempDir, "subsvc-refresh-helpers");
        var store = new AppStore(dir);
        var history = new ProfileHistoryStore(dir);
        var txJournal = new TransactionJournal(dir);
        var recovery = new RecoveryCoordinator(txJournal);
        using var ops = new OperationCoordinator();
        using var api = new ClashApiClient();
        using var core = new CoreManager(store, dir);
        using var sysProxy = new SystemProxyService(store, new NoopSystemProxyBackend());
        var conns = new ConnectionSnapshotService(api);
        var tracker = new ConfigApplyTracker(ConfigInputSnapshot.Create(
            null, null, null, 0, 0, [], store.GetSettings(), null, null));
        var runtime = new RuntimeService(core, api, sysProxy, conns, ops, tracker);
        var host = new RecordingMutationHost();

        Func<string, int, CancellationToken, int, Task<FetchedSubscriptionResult>>? mockFetch = null;
        Func<CancellationToken, Task>? restartCore = null;
        Func<CancellationToken, Task>? startCore = null;

        var svc = new SubscriptionNodeService(store, history, txJournal, recovery, runtime, tracker, new SubscriptionNodeServiceHooks
        {
            Host = host,
            FetchSubscriptionAsync = (url, port, ct, fb) => mockFetch!(url, port, ct, fb),
            RestartCoreIfRunningAsync = ct => restartCore != null ? restartCore(ct) : Task.CompletedTask,
            StartCoreAsync = ct => startCore != null ? startCore(ct) : Task.CompletedTask,
            TrimIfDeepSleep = compact => host.Events.Add($"TrimIfDeepSleep:{compact}")
        }, core);

        static FetchedSubscriptionResult MakeFetched(string nodeName, string server)
        {
            var raw = $"proxies:\n  - {{ name: {nodeName}, type: ss, server: {server}, port: 8388, cipher: aes-128-gcm, password: pw }}\n";
            return new FetchedSubscriptionResult { Raw = raw, Parsed = SubscriptionService.ParseContent(raw) };
        }

        static HydratedSubscription MakeSub(string id, string url, string nodeName, string server) => new()
        {
            Id = id,
            Name = "Refresh Sub",
            Url = url,
            Format = "clash",
            Nodes = [new ProxyNode { Name = nodeName, Type = "ss", Server = server, Port = 8388, Cipher = "aes-128-gcm", Password = "pw" }],
            Raw = $"proxies:\n  - {{ name: {nodeName}, type: ss, server: {server}, port: 8388, cipher: aes-128-gcm, password: pw }}\n"
        };

        // 1. Blank id throws before BeginTxLog / TrimIfDeepSleep
        foreach (var blankId in new[] { "", "   " })
        {
            host.Reset();
            var blankEx = await Assert.ThrowsAsync<KeyNotFoundException>(() => svc.RefreshSubscriptionAsync(blankId));
            Assert.Equal("Subscription not found.", blankEx.Message);
            Assert.Empty(host.Begins);
            Assert.Empty(host.Ends);
            Assert.Empty(host.Events);
        }

        // 2. Succeeded + EndTxLog runs before TrimIfDeepSleep
        var sub = store.SaveSubscription(MakeSub("sub-tx-test", "https://sub.example/v1", "V1-Node", "1.1.1.1"), true);
        host.Reset();
        mockFetch = (_, _, _, _) => Task.FromResult(MakeFetched("V2-Node", "2.2.2.2"));
        await svc.RefreshSubscriptionAsync(sub.Id);

        var okBegin = Assert.Single(host.Begins);
        var okEnd = Assert.Single(host.Ends);
        Assert.Equal("RefreshSubscription", okBegin.Operation);
        Assert.Equal(sub.Id, okBegin.ResourceId);
        Assert.Equal(okBegin.TxId, okEnd.TxId);
        Assert.Equal("RefreshSubscription", okEnd.Operation);
        Assert.Equal(OperationResultStatus.Succeeded, okEnd.Status);
        Assert.Null(okEnd.Detail);
        Assert.True(host.Events.IndexOf("EndTxLog:RefreshSubscription:Succeeded") < host.Events.IndexOf("TrimIfDeepSleep:True"));

        // 3. SourceChanged -> OperationSupersededException + Superseded tx log
        host.Reset();
        mockFetch = (_, _, _, _) =>
        {
            Assert.True(store.TryUpdateSubscriptionMetadata(sub.Id, e => e.Url = "https://sub.example/v2"));
            return Task.FromResult(MakeFetched("Stale-Source", "3.3.3.3"));
        };
        var srcEx = await Assert.ThrowsAsync<OperationSupersededException>(() => svc.RefreshSubscriptionAsync(sub.Id));
        Assert.Equal("Operation on lane 'subscription-refresh' was superseded by a newer request.", srcEx.Message);
        var srcEnd = Assert.Single(host.Ends);
        Assert.Equal(OperationResultStatus.Superseded, srcEnd.Status);
        Assert.Equal(srcEx.Message, srcEnd.Detail);

        // 4. ContentSuperseded -> OperationSupersededException + Superseded tx log
        host.Reset();
        mockFetch = (_, _, _, _) =>
        {
            Assert.True(store.TryRestoreSubscriptionContent(sub.Id, MakeSub(sub.Id, "https://sub.example/v2", "Concurrent-Node", "4.4.4.4"), out _, out _));
            return Task.FromResult(MakeFetched("Stale-Content", "5.5.5.5"));
        };
        var contentEx = await Assert.ThrowsAsync<OperationSupersededException>(() => svc.RefreshSubscriptionAsync(sub.Id));
        Assert.Equal("Operation on lane 'subscription-refresh' was superseded by a newer request.", contentEx.Message);
        var contentEnd = Assert.Single(host.Ends);
        Assert.Equal(OperationResultStatus.Superseded, contentEnd.Status);
        Assert.Equal(contentEx.Message, contentEnd.Detail);

        // 5. Replaced -> KeyNotFoundException + FailedWithoutChange tx log
        host.Reset();
        mockFetch = (_, _, _, _) =>
        {
            Assert.True(store.RemoveSubscription(sub.Id));
            store.SaveSubscription(MakeSub(sub.Id, "https://sub.example/v2", "Replaced-Node", "6.6.6.6"), true);
            return Task.FromResult(MakeFetched("Stale-Replaced", "7.7.7.7"));
        };
        var replacedEx = await Assert.ThrowsAsync<KeyNotFoundException>(() => svc.RefreshSubscriptionAsync(sub.Id));
        Assert.Equal("Subscription was deleted or replaced during update.", replacedEx.Message);
        var replacedEnd = Assert.Single(host.Ends);
        Assert.Equal(OperationResultStatus.FailedWithoutChange, replacedEnd.Status);
        Assert.Equal(replacedEx.Message, replacedEnd.Detail);

        // 6. Deleted -> KeyNotFoundException + FailedWithoutChange tx log
        host.Reset();
        mockFetch = (_, _, _, _) =>
        {
            Assert.True(store.RemoveSubscription(sub.Id));
            return Task.FromResult(MakeFetched("Stale-Deleted", "8.8.8.8"));
        };
        var deletedEx = await Assert.ThrowsAsync<KeyNotFoundException>(() => svc.RefreshSubscriptionAsync(sub.Id));
        Assert.Equal("Subscription was deleted or replaced during update.", deletedEx.Message);
        var deletedEnd = Assert.Single(host.Ends);
        Assert.Equal(OperationResultStatus.FailedWithoutChange, deletedEnd.Status);
        Assert.Equal(deletedEx.Message, deletedEnd.Detail);

        // Re-create subscription for remaining tx-log outcome checks
        store.SaveSubscription(MakeSub(sub.Id, "https://sub.example/v3", "Base-Node", "9.9.9.9"), true);

        // 7. Cancelled -> OperationCanceledException + Cancelled tx log (not Superseded)
        host.Reset();
        using var callerCts = new CancellationTokenSource();
        mockFetch = async (_, _, ct, _) =>
        {
            callerCts.Cancel();
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return MakeFetched("Never-Node", "10.0.0.1");
        };
        var cancelEx = await Assert.ThrowsAsync<TaskCanceledException>(() => svc.RefreshSubscriptionAsync(sub.Id, callerCts.Token));
        Assert.IsNotType<OperationSupersededException>(cancelEx);
        var cancelEnd = Assert.Single(host.Ends);
        Assert.Equal(OperationResultStatus.Cancelled, cancelEnd.Status);
        Assert.Equal(cancelEx.Message, cancelEnd.Detail);

        // 8. Generic exception -> FailedWithoutChange tx log
        host.Reset();
        mockFetch = (_, _, _, _) => Task.FromException<FetchedSubscriptionResult>(new InvalidOperationException("sub fetch boom"));
        var failEx = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.RefreshSubscriptionAsync(sub.Id));
        Assert.Equal("sub fetch boom", failEx.Message);
        var failEnd = Assert.Single(host.Ends);
        Assert.Equal(OperationResultStatus.FailedWithoutChange, failEnd.Status);
        Assert.Equal("sub fetch boom", failEnd.Detail);

        // 9. OperationRecoveryException -> preserves ore.Status + EndTxLog before TrimIfDeepSleep
        host.Reset();
        runtime.CoreIntended = true;
        mockFetch = (_, _, _, _) => Task.FromResult(MakeFetched("Apply-Fail-Node", "10.0.0.2"));
        restartCore = _ => Task.FromException(new InvalidOperationException("apply boom"));
        startCore = _ => Task.FromException(new InvalidOperationException("recovery boom"));
        var recEx = await Assert.ThrowsAsync<OperationRecoveryException>(() => svc.RefreshSubscriptionAsync(sub.Id));
        Assert.Equal(OperationResultStatus.FailedWithRecoveryRequired, recEx.Status);
        var recEnd = Assert.Single(host.Ends);
        Assert.Equal(OperationResultStatus.FailedWithRecoveryRequired, recEnd.Status);
        Assert.Equal(recEx.Message, recEnd.Detail);
        Assert.True(host.Events.IndexOf("EndTxLog:RefreshSubscription:FailedWithRecoveryRequired") < host.Events.IndexOf("TrimIfDeepSleep:True"));
    }

    [Fact]
    public void AppStore_RemoteRuleSetPayloadCache_WarmHitsInvalidationRollbackTrimAndIsolation()
    {
        var caseDir = Path.Combine(_tempDir, "crs-payload-cache");
        var store = new AppStore(caseDir);

        for (var i = 0; i < 3; i++)
        {
            store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = $"crs-{i}",
                Name = $"RuleSet-{i}",
                Url = $"https://rules.example.com/set-{i}.txt",
                Enabled = true,
                Target = "proxy",
                Rules = [$"DOMAIN-SUFFIX,r{i}-a.example.org,PROXY", $"DOMAIN-SUFFIX,r{i}-b.example.org,PROXY"]
            });
        }
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-disabled",
            Name = "DisabledSet",
            Url = "https://rules.example.com/disabled.txt",
            Enabled = false,
            Target = "direct",
            Rules = ["DOMAIN-SUFFIX,disabled.example.org,DIRECT"]
        });

        // TrimMemoryCache clears cached rule-set payloads and forces cold reload from disk
        store.TrimMemoryCache();
        Assert.Equal(0, store.CachedRuleSetCountForTest);
        Assert.Equal(0, store.CachedRuleSetLineCountForTest);

        var reads0 = store.RemoteRuleSetReadCountForTest;
        var coldSnap = store.CaptureConfigBuildSnapshot();
        Assert.Equal(3, coldSnap.EnabledCustomRuleSets.Count);
        Assert.Equal(reads0 + 3, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(3, store.CachedRuleSetCountForTest);
        Assert.Equal(6, store.CachedRuleSetLineCountForTest);

        // Warm CaptureConfigBuildSnapshot: 0 disk reads, 0 pinned files, identical rules
        var readsBeforeWarm = store.RemoteRuleSetReadCountForTest;
        int pinnedDuringWarm = -1;
        store.AfterSnapshotLockBeforeHydrateHookForTest = () => pinnedDuringWarm = store.PinnedSnapshotFileCount;
        StoreConfigBuildSnapshot warmSnap;
        try
        {
            warmSnap = store.CaptureConfigBuildSnapshot();
        }
        finally
        {
            store.AfterSnapshotLockBeforeHydrateHookForTest = null;
        }
        Assert.Equal(0, pinnedDuringWarm);
        Assert.Equal(readsBeforeWarm, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(coldSnap.EnabledCustomRuleSets.Count, warmSnap.EnabledCustomRuleSets.Count);
        for (var i = 0; i < 3; i++)
            Assert.Equal(coldSnap.EnabledCustomRuleSets[i].Rules, warmSnap.EnabledCustomRuleSets[i].Rules);

        // Caller mutation isolation on CaptureConfigBuildSnapshot and GetCustomRuleSet
        warmSnap.EnabledCustomRuleSets[0].Rules.Add("DOMAIN-SUFFIX,mutated-snap.example.org,REJECT");
        warmSnap.EnabledCustomRuleSets[0].Rules[0] = "CORRUPTED";
        var fetched0 = store.GetCustomRuleSet("crs-0");
        Assert.NotNull(fetched0);
        Assert.Equal(readsBeforeWarm, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(["DOMAIN-SUFFIX,r0-a.example.org,PROXY", "DOMAIN-SUFFIX,r0-b.example.org,PROXY"], fetched0!.Rules);
        fetched0.Rules.Clear();

        var verifySnap = store.CaptureConfigBuildSnapshot();
        Assert.Equal(readsBeforeWarm, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(["DOMAIN-SUFFIX,r0-a.example.org,PROXY", "DOMAIN-SUFFIX,r0-b.example.org,PROXY"], verifySnap.EnabledCustomRuleSets[0].Rules);

        // GetCustomRuleSetPreviewRules hits warm cache with 0 disk reads
        var preview = store.GetCustomRuleSetPreviewRules(4, enabledOnly: true);
        Assert.Equal(readsBeforeWarm, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(
            [
                "DOMAIN-SUFFIX,r0-a.example.org,PROXY",
                "DOMAIN-SUFFIX,r0-b.example.org,PROXY",
                "DOMAIN-SUFFIX,r1-a.example.org,PROXY",
                "DOMAIN-SUFFIX,r1-b.example.org,PROXY"
            ],
            preview);

        // Cache miss on disabled rule-set loads once from disk, then serves from cache
        var disabled1 = store.GetCustomRuleSet("crs-disabled");
        Assert.NotNull(disabled1);
        Assert.Equal(readsBeforeWarm + 1, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(["DOMAIN-SUFFIX,disabled.example.org,DIRECT"], disabled1!.Rules);
        var disabled2 = store.GetCustomRuleSet("crs-disabled");
        Assert.Equal(readsBeforeWarm + 1, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(["DOMAIN-SUFFIX,disabled.example.org,DIRECT"], disabled2!.Rules);

        // Single-entry update via SaveCustomRuleSet updates cache without causing disk reads on unchanged sets
        var readsBeforeSave = store.RemoteRuleSetReadCountForTest;
        var updatedInputRules = new List<string> { "DOMAIN-SUFFIX,r1-updated.example.org,PROXY" };
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-1",
            Name = "RuleSet-1",
            Url = "https://rules.example.com/set-1.txt",
            Enabled = true,
            Target = "proxy",
            Rules = updatedInputRules
        });
        updatedInputRules.Add("DOMAIN-SUFFIX,post-save-caller-mutation.example.org,REJECT");

        var afterSaveSnap = store.CaptureConfigBuildSnapshot();
        Assert.Equal(readsBeforeSave, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(["DOMAIN-SUFFIX,r1-updated.example.org,PROXY"], afterSaveSnap.EnabledCustomRuleSets.Single(c => c.Id == "crs-1").Rules);
        Assert.Equal(["DOMAIN-SUFFIX,r0-a.example.org,PROXY", "DOMAIN-SUFFIX,r0-b.example.org,PROXY"], afterSaveSnap.EnabledCustomRuleSets.Single(c => c.Id == "crs-0").Rules);

        // Single-entry refresh via TryCommitCustomRuleSetRefresh reuses cache for previous and updates cache
        var readsBeforeRefresh = store.RemoteRuleSetReadCountForTest;
        Assert.True(store.TryBeginCustomRuleSetRefresh("crs-1", 1000, out var ticket));
        Assert.True(store.TryCommitCustomRuleSetRefresh(
            ticket,
            ["DOMAIN-SUFFIX,r1-refreshed-1.example.org,PROXY", "DOMAIN-SUFFIX,r1-refreshed-2.example.org,PROXY"],
            error: null,
            updatedAt: 2000,
            out var refreshStatus,
            out var prevCrs,
            out var savedCrs));
        Assert.Equal(RefreshCommitStatus.Committed, refreshStatus);
        Assert.Equal(readsBeforeRefresh, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(["DOMAIN-SUFFIX,r1-updated.example.org,PROXY"], prevCrs!.Rules);
        Assert.Equal(["DOMAIN-SUFFIX,r1-refreshed-1.example.org,PROXY", "DOMAIN-SUFFIX,r1-refreshed-2.example.org,PROXY"], savedCrs!.Rules);

        var afterRefreshSnap = store.CaptureConfigBuildSnapshot();
        Assert.Equal(readsBeforeRefresh, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(["DOMAIN-SUFFIX,r1-refreshed-1.example.org,PROXY", "DOMAIN-SUFFIX,r1-refreshed-2.example.org,PROXY"],
            afterRefreshSnap.EnabledCustomRuleSets.Single(c => c.Id == "crs-1").Rules);

        // Rollback via TryRollbackCustomRuleSetContent updates cache and serves rolled-back rules with 0 disk reads
        Assert.True(store.TryRollbackCustomRuleSetContent(
            "crs-1", savedCrs.ObjectGeneration, savedCrs.ContentRevision, prevCrs, out var restored));
        Assert.NotNull(restored);
        Assert.Equal(["DOMAIN-SUFFIX,r1-updated.example.org,PROXY"], restored!.Rules);
        var afterRollbackSnap = store.CaptureConfigBuildSnapshot();
        Assert.Equal(readsBeforeRefresh, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(["DOMAIN-SUFFIX,r1-updated.example.org,PROXY"],
            afterRollbackSnap.EnabledCustomRuleSets.Single(c => c.Id == "crs-1").Rules);

        // RemoveCustomRuleSet evicts removed entry from cache
        var countBeforeRemove = store.CachedRuleSetCountForTest;
        Assert.True(store.RemoveCustomRuleSet("crs-2"));
        Assert.Equal(countBeforeRemove - 1, store.CachedRuleSetCountForTest);
        var afterRemoveSnap = store.CaptureConfigBuildSnapshot();
        Assert.Equal(readsBeforeRefresh, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(2, afterRemoveSnap.EnabledCustomRuleSets.Count);

        // ReplaceSnapshot clears cache so stale entries are never served
        store.ReplaceSnapshot(new BackupData
        {
            CustomRuleSets =
            [
                new HydratedCustomRuleSet
                {
                    Id = "crs-0",
                    Name = "Replaced-0",
                    Url = "https://rules.example.com/replaced-0.txt",
                    Enabled = true,
                    Target = "proxy",
                    Rules = ["DOMAIN-SUFFIX,replaced-0.example.org,PROXY"]
                }
            ]
        });
        Assert.Equal(0, store.CachedRuleSetCountForTest);
        var readsBeforeReplacedSnap = store.RemoteRuleSetReadCountForTest;
        var replacedSnap = store.CaptureConfigBuildSnapshot();
        Assert.Equal(readsBeforeReplacedSnap + 1, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(["DOMAIN-SUFFIX,replaced-0.example.org,PROXY"], Assert.Single(replacedSnap.EnabledCustomRuleSets).Rules);
        var replacedWarmSnap = store.CaptureConfigBuildSnapshot();
        Assert.Equal(readsBeforeReplacedSnap + 1, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(["DOMAIN-SUFFIX,replaced-0.example.org,PROXY"], Assert.Single(replacedWarmSnap.EnabledCustomRuleSets).Rules);

        // Final TrimMemoryCache empties cache and forces reload from disk
        store.TrimMemoryCache();
        Assert.Equal(0, store.CachedRuleSetCountForTest);
        var afterFinalTrimSnap = store.CaptureConfigBuildSnapshot();
        Assert.Equal(readsBeforeReplacedSnap + 2, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(["DOMAIN-SUFFIX,replaced-0.example.org,PROXY"], Assert.Single(afterFinalTrimSnap.EnabledCustomRuleSets).Rules);
    }

    [Fact]
    public void AppStore_RemoteRuleSetPayloadCache_EnforcesBoundedLruEvictionAndRejectsStaleHydration()
    {
        var caseDir = Path.Combine(_tempDir, "crs-payload-cache-lru");
        var store = new AppStore(caseDir);
        store.MaxCachedRuleSetEntriesForTest = 2;

        for (var i = 0; i < 3; i++)
        {
            store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = $"lru-{i}",
                Name = $"Lru-{i}",
                Url = $"https://rules.example.com/lru-{i}.txt",
                Enabled = true,
                Target = "proxy",
                Rules = [$"DOMAIN-SUFFIX,lru{i}-1.example.org,PROXY", $"DOMAIN-SUFFIX,lru{i}-2.example.org,PROXY"]
            });
        }

        // Entry cap = 2: lru-0 was evicted; lru-1 and lru-2 remain cached
        Assert.Equal(2, store.CachedRuleSetCountForTest);
        var reads0 = store.RemoteRuleSetReadCountForTest;

        // Touch lru-1 (hit -> moves to MRU, 0 disk reads)
        Assert.NotNull(store.GetCustomRuleSet("lru-1"));
        Assert.Equal(reads0, store.RemoteRuleSetReadCountForTest);

        // Load lru-0 (miss -> 1 disk read, evicts lru-2 while keeping lru-1)
        Assert.NotNull(store.GetCustomRuleSet("lru-0"));
        Assert.Equal(reads0 + 1, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(2, store.CachedRuleSetCountForTest);

        // lru-1 is still cached (0 disk reads), lru-2 was evicted (1 disk read)
        Assert.NotNull(store.GetCustomRuleSet("lru-1"));
        Assert.Equal(reads0 + 1, store.RemoteRuleSetReadCountForTest);
        Assert.NotNull(store.GetCustomRuleSet("lru-2"));
        Assert.Equal(reads0 + 2, store.RemoteRuleSetReadCountForTest);

        // Line cap enforcement + oversized single rule-set handling
        store.TrimMemoryCache();
        store.MaxCachedRuleSetEntriesForTest = AppStore.DefaultMaxCachedRuleSetEntries;
        store.MaxCachedRuleSetLinesForTest = 5;

        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "lines-a",
            Name = "LinesA",
            Url = "https://rules.example.com/lines-a.txt",
            Enabled = true,
            Target = "proxy",
            Rules = ["DOMAIN,a1.example.org,PROXY", "DOMAIN,a2.example.org,PROXY", "DOMAIN,a3.example.org,PROXY"]
        });
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "lines-b",
            Name = "LinesB",
            Url = "https://rules.example.com/lines-b.txt",
            Enabled = true,
            Target = "proxy",
            Rules = ["DOMAIN,b1.example.org,PROXY", "DOMAIN,b2.example.org,PROXY", "DOMAIN,b3.example.org,PROXY"]
        });
        // lines-a (3 lines) evicted to fit lines-b (3 lines) under cap 5
        Assert.Equal(1, store.CachedRuleSetCountForTest);
        Assert.Equal(3, store.CachedRuleSetLineCountForTest);

        // Oversized single entry (6 lines > cap 5) is skipped without evicting existing cached entries
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "lines-oversized",
            Name = "Oversized",
            Url = "https://rules.example.com/lines-oversized.txt",
            Enabled = false,
            Target = "proxy",
            Rules = ["DOMAIN,o1.example.org,PROXY", "DOMAIN,o2.example.org,PROXY", "DOMAIN,o3.example.org,PROXY",
                     "DOMAIN,o4.example.org,PROXY", "DOMAIN,o5.example.org,PROXY", "DOMAIN,o6.example.org,PROXY"]
        });
        Assert.Equal(1, store.CachedRuleSetCountForTest);
        Assert.Equal(3, store.CachedRuleSetLineCountForTest);

        // Concurrent stale hydration must not overwrite a newer cache entry
        store.MaxCachedRuleSetLinesForTest = AppStore.DefaultMaxCachedRuleSetLines;
        store.TrimMemoryCache();
        store.AfterSnapshotLockBeforeHydrateHookForTest = () =>
        {
            store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "lines-a",
                Name = "LinesA",
                Url = "https://rules.example.com/lines-a.txt",
                Enabled = true,
                Target = "proxy",
                Rules = ["DOMAIN,a-newer.example.org,PROXY"]
            });
        };
        StoreConfigBuildSnapshot racingSnap;
        try
        {
            racingSnap = store.CaptureConfigBuildSnapshot();
        }
        finally
        {
            store.AfterSnapshotLockBeforeHydrateHookForTest = null;
        }
        // The racing snapshot saw the pinned pre-mutation rules
        Assert.Equal(["DOMAIN,a1.example.org,PROXY", "DOMAIN,a2.example.org,PROXY", "DOMAIN,a3.example.org,PROXY"],
            racingSnap.EnabledCustomRuleSets.Single(c => c.Id == "lines-a").Rules);

        // Subsequent warm snapshot must serve the newer cached rules with 0 disk reads
        var readsAfterRace = store.RemoteRuleSetReadCountForTest;
        var postRaceSnap = store.CaptureConfigBuildSnapshot();
        Assert.Equal(readsAfterRace, store.RemoteRuleSetReadCountForTest);
        Assert.Equal(["DOMAIN,a-newer.example.org,PROXY"],
            postRaceSnap.EnabledCustomRuleSets.Single(c => c.Id == "lines-a").Rules);
    }

    [Fact]
    public void AppStore_GetActiveProfileSummary_ReturnsAccurateCountsAndIsolatedMetadataAcrossStates()
    {
        var store = new AppStore(_tempDir);

        // 1. Empty store
        var emptySummary = store.GetActiveProfileSummary(null);
        Assert.Null(emptySummary.ActiveSubscription);
        Assert.Equal(0, emptySummary.SubscriptionCount);
        Assert.Equal(0, emptySummary.EnabledCustomNodeCount);
        Assert.Equal(emptySummary, store.GetActiveProfileSummary(AppConstants.CustomOnlyProfileId));
        Assert.Equal(emptySummary, store.GetActiveProfileSummary("missing-id"));

        // 2. Local-only custom nodes (mix of enabled and disabled)
        var verBeforeCustom = (store.StoreMutationVersion, store.CustomNodesVersion);
        store.SaveCustomNode(new CustomNodeRecord
        {
            Id = "cn-1",
            Enabled = true,
            Node = new ProxyNode { Name = "Local 1", Type = "ss", Server = "1.1.1.1", Port = 8388, Cipher = "aes-256-gcm", Password = "pw1" }
        });
        store.SaveCustomNode(new CustomNodeRecord
        {
            Id = "cn-2",
            Enabled = false,
            Node = new ProxyNode { Name = "Local 2", Type = "ss", Server = "1.1.1.2", Port = 8388, Cipher = "aes-256-gcm", Password = "pw2" }
        });
        store.SaveCustomNode(new CustomNodeRecord
        {
            Id = "cn-3",
            Enabled = true,
            Node = new ProxyNode { Name = "Local 3", Type = "trojan", Server = "1.1.1.3", Port = 443, Password = "pw3" }
        });
        Assert.True(store.StoreMutationVersion > verBeforeCustom.StoreMutationVersion);
        Assert.True(store.CustomNodesVersion > verBeforeCustom.CustomNodesVersion);

        var localOnly = store.GetActiveProfileSummary(AppConstants.CustomOnlyProfileId);
        Assert.Null(localOnly.ActiveSubscription);
        Assert.Equal(0, localOnly.SubscriptionCount);
        Assert.Equal(2, localOnly.EnabledCustomNodeCount);

        // 3. Active subscription alongside inactive subscriptions and custom nodes
        var verBeforeSub = store.StoreMutationVersion;
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-a",
            Name = "Alpha Profile",
            Url = "https://example.com/a",
            Format = "links",
            UserInfo = new SubscriptionUserInfo { Upload = 100, Download = 200, Total = 1000, Expire = 1_900_000_000 },
            Nodes =
            [
                new ProxyNode { Name = "A1", Type = "ss", Server = "a1.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "p1" },
                new ProxyNode { Name = "A2", Type = "ss", Server = "a2.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = "p2" }
            ],
            Raw = "raw-a"
        });
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-b",
            Name = "Beta Profile",
            Url = "https://example.com/b",
            Format = "links",
            Nodes = [new ProxyNode { Name = "B1", Type = "trojan", Server = "b1.example.com", Port = 443, Password = "pb" }],
            Raw = "raw-b"
        });
        Assert.True(store.StoreMutationVersion > verBeforeSub);

        var activeSummary = store.GetActiveProfileSummary("sub-a");
        Assert.NotNull(activeSummary.ActiveSubscription);
        Assert.Equal("sub-a", activeSummary.ActiveSubscription!.Id);
        Assert.Equal("Alpha Profile", activeSummary.ActiveSubscription.Name);
        Assert.Equal(2, activeSummary.ActiveSubscription.NodeCount);
        Assert.Equal(100, activeSummary.ActiveSubscription.UserInfo?.Upload);
        Assert.Equal(200, activeSummary.ActiveSubscription.UserInfo?.Download);
        Assert.Equal(1000, activeSummary.ActiveSubscription.UserInfo?.Total);
        Assert.Equal(1_900_000_000, activeSummary.ActiveSubscription.UserInfo?.Expire);
        Assert.Equal(2, activeSummary.SubscriptionCount);
        Assert.Equal(2, activeSummary.EnabledCustomNodeCount);

        // Returned metadata copy must be isolated from internal store state
        activeSummary.ActiveSubscription.Name = "Mutated";
        activeSummary.ActiveSubscription.UserInfo!.Upload = 999_999;
        var reread = store.GetActiveProfileSummary("sub-a");
        Assert.Equal("Alpha Profile", reread.ActiveSubscription!.Name);
        Assert.Equal(100, reread.ActiveSubscription.UserInfo!.Upload);

        // Custom-only or missing ID returns null active subscription but accurate totals
        var customOnlyWithSubs = store.GetActiveProfileSummary(AppConstants.CustomOnlyProfileId);
        Assert.Null(customOnlyWithSubs.ActiveSubscription);
        Assert.Equal(2, customOnlyWithSubs.SubscriptionCount);
        Assert.Equal(2, customOnlyWithSubs.EnabledCustomNodeCount);

        var unknownId = store.GetActiveProfileSummary("does-not-exist");
        Assert.Null(unknownId.ActiveSubscription);
        Assert.Equal(2, unknownId.SubscriptionCount);
        Assert.Equal(2, unknownId.EnabledCustomNodeCount);
    }

    [Fact]
    public void AppStore_GetActiveProfileSummary_AllocatesSignificantlyLessThanFullListing()
    {
        var store = new AppStore(_tempDir);
        for (var i = 0; i < 20; i++)
        {
            store.SaveSubscription(new HydratedSubscription
            {
                Id = $"sub-{i:00}",
                Name = $"Subscription {i:00}",
                Url = $"https://example.com/sub-{i:00}",
                Format = "links",
                UserInfo = new SubscriptionUserInfo { Upload = 1024L * i, Download = 2048L * i, Total = 1024L * 1024L * 100 },
                Nodes = [new ProxyNode { Name = $"Node-{i}", Type = "ss", Server = $"s{i}.example.com", Port = 8388, Cipher = "aes-256-gcm", Password = $"pw-{i}" }],
                Raw = $"raw-{i}"
            });
        }
        var rawProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"name":"n","type":"vless","server":"1.1.1.1","port":443,"tls":true,"network":"ws"}""")!;
        for (var i = 0; i < 60; i++)
        {
            store.SaveCustomNode(new CustomNodeRecord
            {
                Id = $"cn-{i:000}",
                Enabled = i % 3 != 0,
                Node = new ProxyNode
                {
                    Name = $"Custom-{i:000}",
                    Type = "vless",
                    Server = $"cn{i}.example.com",
                    Port = 443,
                    Uuid = "00000000-0000-0000-0000-000000000001",
                    Tls = true,
                    Alpn = ["h2", "http/1.1"],
                    WsOpts = new WsOptions { Path = "/ws", Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Host"] = $"cn{i}.example.com" } },
                    RawProxy = new Dictionary<string, JsonElement>(rawProxy, StringComparer.Ordinal)
                }
            });
        }

        // Warmup
        _ = store.GetActiveProfileSummary("sub-10");
        _ = store.GetActiveProfileSummary(AppConstants.CustomOnlyProfileId);
        _ = store.ListSubscriptions();
        _ = store.ListCustomNodes();

        const int iterations = 40;

        var beforeFull = GC.GetAllocatedBytesForCurrentThread();
        var fullActiveHits = 0;
        var fullEnabledSum = 0;
        for (var i = 0; i < iterations; i++)
        {
            var subs = store.ListSubscriptions();
            var active = subs.FirstOrDefault(static s => s.Id == "sub-10");
            var enabled = store.ListCustomNodes().Count(static c => c.Enabled);
            if (active != null) fullActiveHits++;
            fullEnabledSum += enabled;
        }
        var fullBytes = GC.GetAllocatedBytesForCurrentThread() - beforeFull;
        Assert.Equal(iterations, fullActiveHits);
        Assert.Equal(iterations * 40, fullEnabledSum);

        var beforeSummary = GC.GetAllocatedBytesForCurrentThread();
        var summaryActiveHits = 0;
        var summarySubSum = 0;
        var summaryEnabledSum = 0;
        for (var i = 0; i < iterations; i++)
        {
            var summary = store.GetActiveProfileSummary("sub-10");
            if (summary.ActiveSubscription != null) summaryActiveHits++;
            summarySubSum += summary.SubscriptionCount;
            summaryEnabledSum += summary.EnabledCustomNodeCount;
        }
        var summaryBytes = GC.GetAllocatedBytesForCurrentThread() - beforeSummary;
        Assert.Equal(iterations, summaryActiveHits);
        Assert.Equal(iterations * 20, summarySubSum);
        Assert.Equal(iterations * 40, summaryEnabledSum);

        var beforeLocalOnly = GC.GetAllocatedBytesForCurrentThread();
        var localOnlyNullHits = 0;
        var localOnlySubSum = 0;
        var localOnlyEnabledSum = 0;
        for (var i = 0; i < iterations; i++)
        {
            var summary = store.GetActiveProfileSummary(AppConstants.CustomOnlyProfileId);
            if (summary.ActiveSubscription == null) localOnlyNullHits++;
            localOnlySubSum += summary.SubscriptionCount;
            localOnlyEnabledSum += summary.EnabledCustomNodeCount;
        }
        var localOnlyBytes = GC.GetAllocatedBytesForCurrentThread() - beforeLocalOnly;
        Assert.Equal(iterations, localOnlyNullHits);
        Assert.Equal(iterations * 20, localOnlySubSum);
        Assert.Equal(iterations * 40, localOnlyEnabledSum);

        _output.WriteLine($"FullList={fullBytes}B ({fullBytes / iterations}B/iter), SummaryActive={summaryBytes}B ({summaryBytes / iterations}B/iter), SummaryLocalOnly={localOnlyBytes}B ({localOnlyBytes / iterations}B/iter)");

        Assert.True(summaryBytes * 50 < fullBytes, $"Expected GetActiveProfileSummary ({summaryBytes}B) to allocate <2% of ListSubscriptions+ListCustomNodes ({fullBytes}B).");
        Assert.Equal(0, localOnlyBytes);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }
}
