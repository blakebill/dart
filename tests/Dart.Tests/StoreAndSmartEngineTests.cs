using System.Runtime.InteropServices;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Smart;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Xunit;

namespace Dart.Tests;

public sealed class StoreAndSmartEngineTests : IDisposable
{
    private readonly string _tempDir;

    public StoreAndSmartEngineTests()
    {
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
    public void SmartSelectionEngine_AppliesHysteresisOutageSuppressionAndPersistence()
    {
        var nodes = new List<ProxyNode>
        {
            new() { Name = "HK-01", Type = "vless", Server = "hk1.example.com", Port = 443 },
            new() { Name = "JP-01", Type = "vless", Server = "jp1.example.com", Port = 443 },
            new() { Name = "SG-01", Type = "vless", Server = "sg1.example.com", Port = 443 },
            new() { Name = "US-01", Type = "vless", Server = "us1.example.com", Port = 443 }
        };

        var engine = new SmartSelectionEngine(_tempDir);
        engine.SetMode("balanced");
        engine.ActivateContext("p1", AppConstants.DefaultTestUrl, nodes);

        var t0 = 1_700_000_000_000L;
        engine.RecordSweep([
            new SmartProbeSample("HK-01", 45, 50),
            new SmartProbeSample("JP-01", 95, 100),
            new SmartProbeSample("SG-01", 120, 125),
            new SmartProbeSample("US-01", 180, 190)
        ], nowOverride: t0);

        var names = nodes.Select(n => n.Name).ToList();
        var pick1 = engine.ChooseBestNode(names, null, null, nowOverride: t0);
        Assert.Equal("HK-01", pick1);

        // Within minimum dwell (30s < 120s), slightly faster JP-01 must NOT steal selection
        engine.RecordSweep([
            new SmartProbeSample("HK-01", 55, 60),
            new SmartProbeSample("JP-01", 35, 38)
        ], nowOverride: t0 + 30_000);
        var pickDwell = engine.ChooseBestNode(names, "HK-01", ["HK-01", "JP-01"], nowOverride: t0 + 30_000);
        Assert.Equal("HK-01", pickDwell);

        // Correlated cohort outage (4/4 fail simultaneously) should not mark healthy HK-01 unavailable
        engine.RecordSweep([
            new SmartProbeSample("HK-01", null, null),
            new SmartProbeSample("JP-01", null, null),
            new SmartProbeSample("SG-01", null, null),
            new SmartProbeSample("US-01", null, null)
        ], nowOverride: t0 + 40_000);

        var qualities = engine.GetNodeQualities();
        Assert.NotEqual("unavailable", qualities["HK-01"].Level);

        engine.Flush();
        Assert.True(File.Exists(Path.Combine(_tempDir, "smart-model-state.json")));

        // Verify legacy/incompatible smart-model-state.json (e.g. array contexts) resets cleanly on disk
        var legacyDir = Path.Combine(_tempDir, "legacy-smart");
        Directory.CreateDirectory(legacyDir);
        var legacyStatePath = Path.Combine(legacyDir, "smart-model-state.json");
        File.WriteAllText(legacyStatePath, """{"version":1,"contexts":[]}""");
        var legacyEngine = new SmartSelectionEngine(legacyDir);
        Assert.True(File.Exists(legacyStatePath + ".legacy.bak"));
        using var repairedDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(legacyStatePath));
        Assert.Equal(System.Text.Json.JsonValueKind.Object, repairedDoc.RootElement.GetProperty("contexts").ValueKind);
        Assert.Empty(legacyEngine.GetNodeQualities());
    }

    [Fact]
    public void UpdateTagComparator_AndRedaction_WorkAsSpecified()
    {
        Assert.True(UpdateService.CompareVersionTags("1.19.29-dart.18", "1.19.29") > 0);
        Assert.True(UpdateService.CompareVersionTags("1.19.29", "1.19.29-alpha.1") > 0);
        Assert.True(UpdateService.CompareVersionTags("1.19.29-dart.18", "1.19.29-dart.4") > 0);

        Assert.Equal("amd64", UpdateService.GetFletchArch(Architecture.X64));
        Assert.Equal("arm64", UpdateService.GetFletchArch(Architecture.Arm64));
        Assert.Equal(("Dart-win-Setup.exe", "Dart.Setup.3.1.0.exe"),
            UpdateService.GetAppInstallerAssetNames(Architecture.X64, "3.1.0"));
        Assert.Equal(("Dart-win-arm64-Setup.exe", (string?)null),
            UpdateService.GetAppInstallerAssetNames(Architecture.Arm64, "3.1.0"));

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

        var sid = UwpLoopbackService.DeriveSidFromFamilyName("Microsoft.WindowsStore_8wekyb3d8bbwe");
        Assert.StartsWith("S-1-15-2-", sid);

        var rawLog = "Fetched https://user:pw@sub.airport.com/link?token=abcdef1234 with uuid 11111111-2222-3333-4444-555555555555 and secret=myTopSecret99";
        var redacted = ToolboxService.RedactText(rawLog, ["myTopSecret99"]);
        Assert.DoesNotContain("myTopSecret99", redacted);
        Assert.DoesNotContain("abcdef1234", redacted);
        Assert.DoesNotContain("11111111-2222-3333-4444-555555555555", redacted);
        Assert.Contains("<uuid>", redacted);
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
        Assert.Equal(Fingerprints.NodeFingerprint(parsedA.Nodes[0]), Fingerprints.NodeFingerprint(parsedB.Nodes[0]));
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

        // 3. SmartSelectionEngine sanitizes null nested objects in smart-model-state.json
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
        var engine = new SmartSelectionEngine(smartDir);
        engine.ActivateContext("sub1", AppConstants.DefaultTestUrl, [new ProxyNode { Name = "N1", Type = "ss", Server = "1.1.1.1", Port = 8388 }]);
        engine.RecordSweep([new SmartProbeSample("N1", 42, 48, IsFresh: true)]);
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

        Assert.True(Dart.Core.Runtime.ElevatedTunHelperServer.ValidateStartRequest(new Dart.Core.Runtime.TunHelperStartRequest
        {
            BinPath = validBin,
            ConfigYamlPath = validCfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, out _));

        Assert.False(Dart.Core.Runtime.ElevatedTunHelperServer.ValidateStartRequest(new Dart.Core.Runtime.TunHelperStartRequest
        {
            BinPath = retiredBin,
            ConfigYamlPath = validCfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, out _));

        Assert.False(Dart.Core.Runtime.ElevatedTunHelperServer.ValidateStartRequest(new Dart.Core.Runtime.TunHelperStartRequest
        {
            BinPath = evilBin,
            ConfigYamlPath = validCfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, out _));

        Assert.False(Dart.Core.Runtime.ElevatedTunHelperServer.ValidateStartRequest(new Dart.Core.Runtime.TunHelperStartRequest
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
                new Dart.Core.Runtime.TunHelperStartRequest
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
        var derived = UwpLoopbackService.DeriveSidFromFamilyName("Microsoft.WindowsStore_8wekyb3d8bbwe");
        var parsed = UwpLoopbackService.ParseValidAppContainerSids([
            "  " + derived + "  ",
            derived.ToLowerInvariant(),
            "S-1-5-18", // not an AppContainer SID
            "not-a-sid",
            "S-1-15-2-99999999999999999999999999999999" // sub-authority overflow
        ]);

        Assert.Single(parsed);
        Assert.Equal(derived, parsed[0].Sid, ignoreCase: true);

        var roundTripped = new System.Security.Principal.SecurityIdentifier(parsed[0].BinarySid, 0);
        Assert.Equal(derived, roundTripped.Value, ignoreCase: true);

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
        var smart = new SmartSelectionEngine(smartNullDir);
        smart.ActivateContext("sub-x", AppConstants.DefaultTestUrl, [new ProxyNode { Name = "N1", Type = "ss", Server = "1.1.1.1", Port = 8388 }]);
        smart.Flush();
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

        // 3. SmartSelectionEngine migrates legacy "mihomo:{subId}:{testUrl}" context hash to "dart:{subId}:{testUrl}" in-place
        var smartDir = Path.Combine(_tempDir, "smart-legacy-hash");
        Directory.CreateDirectory(smartDir);
        const string subId = "sub-compat-1";
        const string testUrl = "https://www.gstatic.com/generate_204";
        var legacyHash = FileUtils.Sha256Hex($"mihomo:{subId}:{testUrl}")[..32];
        var newHash = FileUtils.Sha256Hex($"dart:{subId}:{testUrl}")[..32];
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var legacySmartDoc = new SmartStoreDocument
        {
            Version = 1,
            Contexts = new Dictionary<string, SmartContextEntry>(StringComparer.Ordinal)
            {
                [legacyHash] = new SmartContextEntry
                {
                    SavedAt = nowMs,
                    Selected = "HK-01",
                    SelectedAt = nowMs,
                    Nodes = new Dictionary<string, SmartNodeState>(StringComparer.Ordinal)
                    {
                        ["HK-01"] = new SmartNodeState
                        {
                            Attempts = 8,
                            EffectiveAttempts = 8,
                            Samples = 8,
                            EffectiveSamples = 8,
                            Ewma = 42.0,
                            PrimaryEwma = 42.0,
                            LastSeen = nowMs,
                            LastDecay = nowMs
                        }
                    }
                }
            }
        };
        var stateFile = Path.Combine(smartDir, "smart-model-state.json");
        File.WriteAllText(stateFile, System.Text.Json.JsonSerializer.Serialize(legacySmartDoc, Dart.Core.Serialization.DartJsonContext.Default.SmartStoreDocument));

        var engine = new SmartSelectionEngine(smartDir);
        engine.ActivateContext(subId, testUrl, [new ProxyNode { Name = "HK-01", Type = "ss", Server = "hk.example.com", Port = 8388 }]);
        var qualities = engine.GetNodeQualities();
        Assert.True(qualities.ContainsKey("HK-01"));
        Assert.True(qualities["HK-01"].Ewma > 0);
        engine.Flush();
        var persistedState = File.ReadAllText(stateFile);
        Assert.Contains(newHash, persistedState);
        Assert.DoesNotContain(legacyHash, persistedState);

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

        store.SaveSubscription(new HydratedSubscription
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

        // Concurrent user metadata edits while fetch is in flight
        Assert.True(store.TryUpdateSubscriptionMetadata("sub-live", e =>
        {
            e.Name = "Edited Name";
            e.Url = "https://example.com/new";
            e.AutoUpdateMinutes = 180;
            e.UpdateViaProxy = true;
        }));
        Assert.False(store.TryUpdateSubscriptionMetadata("missing-sub", e => e.Name = "Nope"));

        var parsed = new Dart.Core.Parsers.ParsedSubscriptionResult
        {
            Format = "links",
            Nodes = [new ProxyNode { Name = "JP-02", Type = "ss", Server = "2.2.2.2", Port = 8388, Cipher = "aes-128-gcm", Password = "pw2" }]
        };
        var ok = store.TryCommitSubscriptionRefresh(
            "sub-live", parsed, "ss://v2", new SubscriptionUserInfo { Total = 1000, Download = 250 },
            attemptedAt: 1001, updatedAt: 1002, out var prev, out var saved);
        Assert.True(ok);
        Assert.NotNull(prev);
        Assert.NotNull(saved);
        Assert.Equal("ss://v1", prev!.Raw);
        Assert.Equal("HK-01", prev.Nodes[0].Name);
        Assert.Equal("Edited Name", saved!.Name);
        Assert.Equal("https://example.com/new", saved.Url);
        Assert.Equal(180, saved.AutoUpdateMinutes);
        Assert.True(saved.UpdateViaProxy);
        Assert.Equal("JP-02", saved.Nodes[0].Name);
        Assert.Equal("ss://v2", saved.Raw);
        Assert.Equal(1000, saved.UserInfo?.Total);
        Assert.Single(saved.FallbackNodes!);

        // Deleting before refresh commit must NOT resurrect the subscription
        Assert.True(store.RemoveSubscription("sub-live"));
        Assert.False(store.TryCommitSubscriptionRefresh(
            "sub-live", parsed, "ss://v3", null, 2001, 2002, out var delPrev, out var delSaved));
        Assert.Null(delPrev);
        Assert.Null(delSaved);
        Assert.Empty(store.ListSubscriptions());

        // Custom rule-set refresh preserves live edits and never resurrects deleted rule-sets
        store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = "crs-live",
            Name = "Rule A",
            Url = "https://example.com/r.txt",
            Target = "direct",
            Enabled = true,
            AutoUpdateMinutes = 120,
            Rules = ["DOMAIN-SUFFIX,a.com,DIRECT"]
        });
        Assert.True(store.TryCommitCustomRuleSetRefresh("crs-live", null, "network timeout", 3001, 3002, out var enErr));
        Assert.True(enErr);
        Assert.Equal("network timeout", store.GetCustomRuleSet("crs-live")!.Error);
        Assert.Single(store.GetCustomRuleSet("crs-live")!.Rules);

        Assert.True(store.TryCommitCustomRuleSetRefresh(
            "crs-live", ["DOMAIN-SUFFIX,b.com,DIRECT", "DOMAIN-SUFFIX,c.com,DIRECT"], null, 4001, 4002, out var enOk));
        Assert.True(enOk);
        var updatedCrs = store.GetCustomRuleSet("crs-live")!;
        Assert.Null(updatedCrs.Error);
        Assert.Equal(2, updatedCrs.Rules.Count);
        Assert.Equal("Rule A", updatedCrs.Name);

        Assert.True(store.RemoveCustomRuleSet("crs-live"));
        Assert.False(store.TryCommitCustomRuleSetRefresh("crs-live", ["DOMAIN-SUFFIX,z.com,DIRECT"], null, 5001, 5002, out var enDel));
        Assert.False(enDel);
        Assert.Empty(store.ListCustomRuleSets());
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
