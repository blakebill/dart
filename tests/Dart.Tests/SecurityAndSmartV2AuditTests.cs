using System.Buffers;
using System.IO.Pipes;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Smart;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Xunit;

namespace Dart.Tests;

public sealed class SecurityAndSmartV2AuditTests : IDisposable
{
    private readonly string _tempDir;

    public SecurityAndSmartV2AuditTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dart-sec-smartv2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void ClashYamlParser_NonMergeAliasBomb_RejectedByGlobalNodeBudget()
    {
        // Classic billion-laughs-style YAML non-merge sequence alias amplification (8^7 = 2,097,152 leaves > 2,000,000 cap)
        const string yamlBomb = """
            proxies:
              - name: bomb
                type: ss
                server: 1.2.3.4
                port: 8388
                cipher: aes-256-gcm
                password: secret
                x-a: &a [1, 2, 3, 4, 5, 6, 7, 8]
                x-b: &b [*a, *a, *a, *a, *a, *a, *a, *a]
                x-c: &c [*b, *b, *b, *b, *b, *b, *b, *b]
                x-d: &d [*c, *c, *c, *c, *c, *c, *c, *c]
                x-e: &e [*d, *d, *d, *d, *d, *d, *d, *d]
                x-f: &f [*e, *e, *e, *e, *e, *e, *e, *e]
                x-g: &g [*f, *f, *f, *f, *f, *f, *f, *f]
                x-h: &h [*g, *g, *g, *g, *g, *g, *g, *g]
            """;

        var ex = Assert.Throws<InvalidDataException>(() => ClashYamlParser.Parse(yamlBomb));
        Assert.Contains("node budget", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ElevatedTunHelper_SecurityHardening_AclConfigValidationAndStagingAllowlist()
    {
        // 1. Service workdir ACL must NEVER grant BuiltinUsersSid read/access
        if (OperatingSystem.IsWindows())
        {
            var sec = ElevatedTunHelperServer.BuildProtectedWorkDirectorySecurity();
            var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .ToList();
            var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            Assert.DoesNotContain(rules, r => r.IdentityReference.Equals(usersSid));
            Assert.Contains(rules, r => r.IdentityReference.Equals(systemSid) && r.AccessControlType == AccessControlType.Allow);
            Assert.Contains(rules, r => r.IdentityReference.Equals(adminsSid) && r.AccessControlType == AccessControlType.Allow);
        }

        // 2. Service config validation blocks dangerous keys, non-loopback controller, and empty secret
        string[] forbiddenConfigs =
        [
            "mixed-port: 7890\nlisteners:\n  - name: evil\n    type: mixed\n    port: 9999\n",
            "mixed-port: 7890\nexternal-controller-tls: 127.0.0.1:9443\n",
            "mixed-port: 7890\nexternal-controller-unix: /tmp/evil.sock\n",
            "mixed-port: 7890\nexternal-controller-pipe: \\\\.\\pipe\\evil\n",
            "mixed-port: 7890\ngeox-url:\n  geoip: https://evil.example/geoip.dat\n",
            "mixed-port: 7890\nexternal-controller: 0.0.0.0:9090\nsecret: strong-token-123\n",
            "mixed-port: 7890\nexternal-controller: 127.0.0.1:9090\n",
            "mixed-port: 7890\nexternal-controller: 127.0.0.1:9090\nsecret: ''\n",
        ];
        foreach (var badYaml in forbiddenConfigs)
        {
            Assert.False(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(badYaml, out _, out var err),
                $"Expected forbidden service config to fail validation:\n{badYaml}");
            Assert.False(string.IsNullOrWhiteSpace(err));
        }

        const string validYaml = """
            mixed-port: 7890
            allow-lan: false
            external-controller: 127.0.0.1:9090
            secret: 8f9a7b6c5d4e3f2a1b0c9d8e7f6a5b4c
            proxies: []
            """;
        Assert.True(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(validYaml, out _, out var validErr), validErr);

        // 3. Staged service file allowlist blocks arbitrary untrusted DLLs and path traversal
        Assert.True(ElevatedTunHelperServer.IsAllowedStagedServiceFile("Dart.exe"));
        Assert.True(ElevatedTunHelperServer.IsAllowedStagedServiceFile("Dart.Core.dll"));
        Assert.True(ElevatedTunHelperServer.IsAllowedStagedServiceFile("Microsoft.UI.Xaml.dll"));
        Assert.True(ElevatedTunHelperServer.IsAllowedStagedServiceFile("vcruntime140_1.dll"));
        Assert.False(ElevatedTunHelperServer.IsAllowedStagedServiceFile("evil.dll"));
        Assert.False(ElevatedTunHelperServer.IsAllowedStagedServiceFile("version.dll"));
        Assert.False(ElevatedTunHelperServer.IsAllowedStagedServiceFile("..\\Dart.exe"));
        Assert.False(ElevatedTunHelperServer.IsAllowedStagedServiceFile("sub/Dart.Core.dll"));
        Assert.False(ElevatedTunHelperServer.IsAllowedStagedServiceFile(""));
    }

    [Fact]
    public async Task ElevatedTunHelper_RejectsProtectedServiceAndSystemRoots_AndInvokesImpersonationScope()
    {
        if (!OperatingSystem.IsWindows()) return;

        var restrictedDirs = new[]
        {
            ElevatedTunHelperServer.ProtectedServiceDirectory,
            ElevatedTunHelperServer.ProtectedServiceWorkDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        }.Where(static p => !string.IsNullOrWhiteSpace(p)).ToArray();

        Assert.NotEmpty(restrictedDirs);
        Assert.False(ElevatedTunHelperServer.IsRestrictedClientDataPath(_tempDir));

        var rtDir = Path.Combine(_tempDir, "rt");
        var coreDir = Path.Combine(rtDir, "core");
        var pinnedDir = Path.Combine(_tempDir, "pinned");
        Directory.CreateDirectory(coreDir);
        Directory.CreateDirectory(pinnedDir);
        var pinnedBin = Path.Combine(pinnedDir, AppConstants.FletchBinaryName);
        var validCfg = Path.Combine(coreDir, "config.yaml");
        await File.WriteAllTextAsync(pinnedBin, "stub");
        await File.WriteAllTextAsync(validCfg, "mixed-port: 27890\nmode: rule\n");

        foreach (var restricted in restrictedDirs)
        {
            Assert.True(ElevatedTunHelperServer.IsRestrictedClientDataPath(restricted), $"Expected restricted root: {restricted}");
            var nestedCfg = Path.Combine(restricted, "config.yaml");
            Assert.True(ElevatedTunHelperServer.IsRestrictedClientDataPath(nestedCfg), $"Expected restricted file: {nestedCfg}");

            var req = new TunHelperStartRequest
            {
                BinPath = pinnedBin,
                ConfigYamlPath = nestedCfg,
                CoreDataDirectory = restricted,
                RuntimeDirectory = rtDir,
                EnableTun = true
            };
            Assert.False(ElevatedTunHelperServer.ValidateStartRequest(req, pinnedBin, out var err));
            Assert.Contains("protected service or system", err, StringComparison.OrdinalIgnoreCase);
        }

        // Verify impersonation scope delegate is invoked for validation, config read, and file copy, and fails closed
        var scopeCalls = 0;
        Action<Action> trackingScope = action => { scopeCalls++; action(); };
        var validReq = new TunHelperStartRequest
        {
            BinPath = pinnedBin,
            ConfigYamlPath = validCfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        };
        Assert.True(ElevatedTunHelperServer.ValidateStartRequest(validReq, pinnedBin, trackingScope, out var okErr), okErr);
        Assert.Equal(1, scopeCalls);

        var (readText, readErr) = await ElevatedTunHelperServer.ReadValidatedRegularFileTextAsync(
            validCfg, 1024 * 1024, CancellationToken.None, trackingScope);
        Assert.Null(readErr);
        Assert.Contains("mixed-port: 27890", readText);
        Assert.Equal(2, scopeCalls);

        var copyDst = Path.Combine(pinnedDir, "copied.yaml");
        Assert.True(ElevatedTunHelperServer.CopyRegularFileNoReparseAtomic(validCfg, copyDst, runAsClient: trackingScope));
        Assert.Equal(3, scopeCalls);

        Action<Action> denyScope = _ => throw new UnauthorizedAccessException("Impersonation denied");
        Assert.False(ElevatedTunHelperServer.ValidateStartRequest(validReq, pinnedBin, denyScope, out var denyErr));
        Assert.Contains("Impersonation denied", denyErr, StringComparison.Ordinal);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ElevatedTunHelperServer.ReadValidatedRegularFileTextAsync(validCfg, 1024 * 1024, CancellationToken.None, denyScope));
        Assert.Throws<UnauthorizedAccessException>(() =>
            ElevatedTunHelperServer.CopyRegularFileNoReparseAtomic(validCfg, copyDst, runAsClient: denyScope));
    }

    [Fact]
    public async Task ElevatedTunHelper_PipeCommands_RequireImpersonationAndEnforceClientFileAcls()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var identity = WindowsIdentity.GetCurrent();
        var currentUser = identity.User;
        Assert.NotNull(currentUser);
        var currentSid = currentUser!.Value;

        var rtDir = Path.Combine(_tempDir, "imp-rt");
        var coreDir = Path.Combine(rtDir, "core");
        var providersDir = Path.Combine(coreDir, "providers");
        var pinnedDir = Path.Combine(_tempDir, "imp-pinned");
        Directory.CreateDirectory(providersDir);
        Directory.CreateDirectory(pinnedDir);

        var pinnedBin = Path.Combine(pinnedDir, AppConstants.FletchBinaryName);
        var cfgPath = Path.Combine(coreDir, "config.yaml");
        var geoPath = Path.Combine(coreDir, AppConstants.FletchGeoDataFileName);
        var providerPath = Path.Combine(providersDir, "local.yaml");
        var workDir = Path.Combine(pinnedDir, "workdir");
        var syncedCfg = Path.Combine(workDir, "config.yaml");
        var syncedGeo = Path.Combine(workDir, AppConstants.FletchGeoDataFileName);
        var syncedProvider = Path.Combine(workDir, "providers", "local.yaml");

        await File.WriteAllTextAsync(pinnedBin, "stub");
        await File.WriteAllTextAsync(cfgPath, """
            mixed-port: 27890
            mode: rule
            proxy-providers:
              local:
                type: file
                path: ./providers/local.yaml
            """);
        await File.WriteAllTextAsync(geoPath, "fgd-test-payload");
        await File.WriteAllTextAsync(providerPath, "proxies: []\n");

        static string EncodeReq(string bin, string cfg, string cDir, string rDir) =>
            Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
                new TunHelperStartRequest
                {
                    BinPath = bin,
                    ConfigYamlPath = cfg,
                    CoreDataDirectory = cDir,
                    RuntimeDirectory = rDir,
                    EnableTun = true
                },
                DartJsonContext.Compact.TunHelperStartRequest));

        var reqB64 = EncodeReq(pinnedBin, cfgPath, coreDir, rtDir);
        var geoDirB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(coreDir));

        async Task RunPipeSessionAsync(TokenImpersonationLevel level, Func<StreamWriter, StreamReader, Task> clientBody)
        {
            var pipeName = $"DartTunImpTest_{Guid.NewGuid():N}";
            using var server = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var serverTask = Task.Run(async () =>
            {
                using var cts = new CancellationTokenSource(8000);
                await server.WaitForConnectionAsync(cts.Token);
                return await ElevatedTunHelperServer.ServeConnectedClientAsync(
                    server, null, currentSid, 0, new Lock(), () => null, _ => { }, () => Task.CompletedTask,
                    cts.Token, pinnedCorePath: pinnedBin);
            });

            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, level);
            await client.ConnectAsync(5000);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);

            await clientBody(writer, reader);
            await serverTask;
        }

        // 1. Identification-level client must fail closed on all file-reading commands
        await RunPipeSessionAsync(TokenImpersonationLevel.Identification, async (writer, reader) =>
        {
            await writer.WriteLineAsync("SYNC_CONFIG " + reqB64);
            Assert.StartsWith("ERR ", await reader.ReadLineAsync() ?? "");
            Assert.False(File.Exists(syncedCfg));

            await writer.WriteLineAsync("SYNC_GEODATA " + geoDirB64);
            Assert.StartsWith("ERR ", await reader.ReadLineAsync() ?? "");
            Assert.False(File.Exists(syncedGeo));

            await writer.WriteLineAsync("RELOAD " + reqB64);
            Assert.StartsWith("ERR ", await reader.ReadLineAsync() ?? "");

            await writer.WriteLineAsync("START " + reqB64);
            Assert.StartsWith("ERR ", await reader.ReadLineAsync() ?? "");

            await writer.WriteLineAsync("QUIT");
            Assert.Equal("BYE", await reader.ReadLineAsync());
        });

        // 2. Anonymous-level client must fail closed
        await RunPipeSessionAsync(TokenImpersonationLevel.Anonymous, async (writer, reader) =>
        {
            await writer.WriteLineAsync("SYNC_CONFIG " + reqB64);
            Assert.StartsWith("ERR ", await reader.ReadLineAsync() ?? "");
            Assert.False(File.Exists(syncedCfg));
        });

        // 3. Impersonation-level client enforces ACLs (access denied on unreadable files) and rejects system roots
        var denyReadRule = new FileSystemAccessRule(currentUser, FileSystemRights.ReadData, AccessControlType.Deny);
        void SetDenyRead(string path, bool deny)
        {
            var fi = new FileInfo(path);
            var sec = fi.GetAccessControl();
            if (deny) sec.AddAccessRule(denyReadRule);
            else sec.RemoveAccessRule(denyReadRule);
            fi.SetAccessControl(sec);
        }

        SetDenyRead(cfgPath, true);
        SetDenyRead(geoPath, true);
        SetDenyRead(providerPath, true);
        try
        {
            await RunPipeSessionAsync(TokenImpersonationLevel.Impersonation, async (writer, reader) =>
            {
                // System/service roots must be rejected for SYNC_GEODATA
                var winDirB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
                await writer.WriteLineAsync("SYNC_GEODATA " + winDirB64);
                Assert.StartsWith("ERR ", await reader.ReadLineAsync() ?? "");

                // Unreadable config.yaml must fail with Win32 error 5 (ERROR_ACCESS_DENIED) and not stage workdir\config.yaml
                await writer.WriteLineAsync("SYNC_CONFIG " + reqB64);
                var cfgDeniedReply = await reader.ReadLineAsync() ?? "";
                Assert.StartsWith("ERR ", cfgDeniedReply);
                Assert.Contains("Win32 error 5", cfgDeniedReply, StringComparison.OrdinalIgnoreCase);
                Assert.False(File.Exists(syncedCfg));

                // Unreadable GeoData file must not be staged into workdir
                await writer.WriteLineAsync("SYNC_GEODATA " + geoDirB64);
                Assert.Equal("OK", await reader.ReadLineAsync());
                Assert.False(File.Exists(syncedGeo));

                // Readable config.yaml with unreadable provider file must stage config.yaml but NOT the unreadable provider file
                SetDenyRead(cfgPath, false);
                await writer.WriteLineAsync("SYNC_CONFIG " + reqB64);
                Assert.Equal("OK", await reader.ReadLineAsync());
                Assert.True(File.Exists(syncedCfg));
                Assert.False(File.Exists(syncedProvider));
                Assert.False(File.Exists(syncedGeo));

                // Once all source files are readable by the client, SYNC_CONFIG stages config, GeoData, and provider files
                SetDenyRead(geoPath, false);
                SetDenyRead(providerPath, false);
                await writer.WriteLineAsync("SYNC_CONFIG " + reqB64);
                Assert.Equal("OK", await reader.ReadLineAsync());
                Assert.True(File.Exists(syncedGeo));
                Assert.True(File.Exists(syncedProvider));

                await writer.WriteLineAsync("QUIT");
                Assert.Equal("BYE", await reader.ReadLineAsync());
            });
        }
        finally
        {
            try { SetDenyRead(cfgPath, false); } catch { }
            try { SetDenyRead(geoPath, false); } catch { }
            try { SetDenyRead(providerPath, false); } catch { }
        }
    }

    [Fact]
    public async Task ToolboxService_PerLineLogRedaction_AndRealityRawProxySecretHarvesting()
    {
        var dir = Path.Combine(_tempDir, "toolbox-redact");
        var store = new AppStore(dir);
        var core = new CoreManager(store);
        using var api = new ClashApiClient();
        api.Configure(9090, "secret-api-token-xyz");

        var rawProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""
            {
              "name": "RawNode",
              "type": "vless",
              "server": "1.2.3.4",
              "port": 443,
              "uuid": "11111111-2222-3333-4444-555555555555",
              "obfs-password": "raw-salamander-secret-999",
              "reality-opts": {
                "public-key": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                "short-id": "0123456789abcdef"
              },
              "ws-opts": {
                "headers": {
                  "Authorization": "Bearer super-secret-header-token"
                }
              }
            }
            """)!;

        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-sec",
            Name = "SecSub",
            Format = "clash",
            Nodes =
            [
                new ProxyNode
                {
                    Name = "RealityNode",
                    Type = "vless",
                    Server = "2.3.4.5",
                    Port = 443,
                    Uuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                    Reality = new RealityOptions
                    {
                        PublicKey = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB",
                        ShortId = "fedcba9876543210"
                    }
                },
                new ProxyNode
                {
                    Name = "RawNode",
                    Type = "vless",
                    Server = "1.2.3.4",
                    Port = 443,
                    RawProxy = rawProxy
                }
            ]
        });

        var toolbox = new ToolboxService(store, core, api,
            () => Task.FromResult((new HydratedSubscription(), new BuiltCoreConfig())));
        var sample = string.Join('\n',
            "line1 pk=BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB sid=fedcba9876543210",
            "line2 obfs=raw-salamander-secret-999 hdr=Bearer super-secret-header-token",
            "line3 rawpk=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA rawsid=0123456789abcdef");
        var redacted = toolbox.RedactForExport(sample);
        Assert.DoesNotContain("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB", redacted);
        Assert.DoesNotContain("fedcba9876543210", redacted);
        Assert.DoesNotContain("raw-salamander-secret-999", redacted);
        Assert.DoesNotContain("Bearer super-secret-header-token", redacted);
        Assert.DoesNotContain("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", redacted);
        Assert.DoesNotContain("0123456789abcdef", redacted);

        // Diagnostic bundle must redact logs line-by-line so a URL query on line 1 never swallows line 2
        core.AppendGuiLog("fetch https://sub.example.com/api?token=abc12345&flag=1");
        core.AppendGuiLog("normal-second-line-must-survive");
        var bundlePath = Path.Combine(_tempDir, "diag-bundle.json");
        await toolbox.ExportDiagnosticBundleAsync(bundlePath, systemProxyOn: false);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(bundlePath));
        var exportedLines = doc.RootElement.GetProperty("logs").EnumerateArray()
            .Select(e => e.GetProperty("line").GetString() ?? "")
            .ToList();
        Assert.Contains(exportedLines, l => l.Contains("https://sub.example.com/api?<redacted>", StringComparison.Ordinal));
        Assert.DoesNotContain(exportedLines, l => l.Contains("token=abc12345", StringComparison.Ordinal));
        Assert.Contains(exportedLines, l => l.Contains("normal-second-line-must-survive", StringComparison.Ordinal));
    }

    private static byte[] BuildValidPeStub(byte marker) => TestFixtures.BuildValidPeStub(marker);

    [Fact]
    public async Task RecoveryCoordinator_StartupReconcile_PreservesPrevFilesUntilJournalRollbackCompletes()
    {
        var dir = Path.Combine(_tempDir, "recovery-order");
        var noBin = Path.Combine(_tempDir, "no-bin-rec");
        Directory.CreateDirectory(noBin);

        using var ctrl = new DartController(dir, bundledBinDirectory: noBin);
        Directory.CreateDirectory(ctrl.Core.FletchDirectory);

        // Both active fletch.exe (new) and fletch.exe.prev (good previous) are valid 512 KiB PEs.
        // If unjournaled .prev cleanup ran BEFORE TransactionJournal rollback, RestorePreviousCoreBinaryIfBroken()
        // would see a valid active PE and DELETE fletch.exe.prev, breaking the pending UpdateCoreBinary rollback.
        var goodBinary = BuildValidPeStub(0x42);
        var newBinary = BuildValidPeStub(0x99);
        var goodSha = FileUtils.Sha256Hex(goodBinary);
        var activeFletchPath = Path.Combine(ctrl.Core.FletchDirectory, AppConstants.FletchBinaryName);
        await File.WriteAllBytesAsync(ctrl.Core.FletchPreviousBinaryPath, goodBinary);
        await File.WriteAllTextAsync(ctrl.Core.FletchPreviousVersionMarkerPath, "0.22.0");
        await File.WriteAllBytesAsync(activeFletchPath, newBinary);
        await File.WriteAllTextAsync(ctrl.Core.FletchVersionMarkerPath, "0.22.1");

        // Record a pending UpdateCoreBinary RollingBack journal entry targeting the previous binary digest
        var journal = new TransactionJournal(dir);
        journal.Begin(
            operationType: "UpdateCoreBinary",
            resourceId: AppConstants.FletchBinaryName,
            previousValue: "0.22.0",
            targetValue: "0.22.1",
            phase: "RollingBack",
            previousRevision: $"sha256:{goodSha}",
            failureReason: "core-update-interrupted");

        await ctrl.ReconcileStartupConsistencyAsync();

        var restored = await File.ReadAllBytesAsync(activeFletchPath);
        Assert.Equal(goodBinary, restored);
        Assert.Equal("0.22.0", (await File.ReadAllTextAsync(ctrl.Core.FletchVersionMarkerPath)).Trim());
        Assert.Empty(journal.ListPending());
    }

    [Fact]
    public async Task ClashApiClient_SmartV2AndHaloEndpoints_DeserializeAndUnpinCleanly()
    {
        var requests = new List<(string Method, string Path, string Body)>();
        var deleteMode = 204; // First test 204 DELETE /proxies/{name}/smart/pin, then 404 fallback to PUT {"name":""}

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(10_000);

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                using (client)
                using (var ns = client.GetStream())
                {
                    var buf = new byte[8192];
                    var total = 0;
                    var headerEnd = -1;
                    while (total < buf.Length)
                    {
                        var n = await ns.ReadAsync(buf.AsMemory(total), serverCts.Token);
                        if (n <= 0) break;
                        total += n;
                        var cur = Encoding.UTF8.GetString(buf, 0, total);
                        headerEnd = cur.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (headerEnd >= 0) break;
                    }
                    if (headerEnd < 0) continue;
                    var rawReq = Encoding.UTF8.GetString(buf, 0, total);
                    var headerPart = rawReq[..headerEnd];
                    var reqLines = headerPart.Split("\r\n");
                    var parts = reqLines[0].Split(' ');
                    var method = parts[0];
                    var path = parts[1];
                    var contentLen = 0;
                    foreach (var line in reqLines.Skip(1))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                            && int.TryParse(line[15..].Trim(), out var cl))
                            contentLen = cl;
                    }
                    var bodyStartByte = Encoding.UTF8.GetByteCount(headerPart) + 4;
                    while (total - bodyStartByte < contentLen && total < buf.Length)
                    {
                        var n = await ns.ReadAsync(buf.AsMemory(total), serverCts.Token);
                        if (n <= 0) break;
                        total += n;
                    }
                    var body = contentLen > 0 && total >= bodyStartByte + contentLen
                        ? Encoding.UTF8.GetString(buf, bodyStartByte, contentLen)
                        : "";
                    lock (requests) requests.Add((method, path, body));

                    var (statusLine, respBody) = (method, path) switch
                    {
                        ("DELETE", var p) when p.EndsWith("/smart/pin", StringComparison.Ordinal) =>
                            deleteMode == 204 ? ("204 No Content", "") : ("404 Not Found", "{}"),
                        ("PUT", var p) when p.StartsWith("/proxies/", StringComparison.Ordinal) =>
                            ("204 No Content", ""),
                        ("GET", var p) when p.Contains("/smart?limit=", StringComparison.Ordinal) =>
                            ("200 OK", """{"group":"🧠 Smart","mode":"balanced","preferred":"","egressGeneration":4,"members":[{"tag":"HK-01","alive":true,"ewmaRttMs":45.2,"jitterMs":4.1,"throughputKbps":88000,"failureRate":0.0,"samples":10,"cost":0.15}],"buckets":[{"network":"tcp","bucket":"github.com","selected":"HK-01","ttlRemainingMs":510000}],"decisions":[{"sequence":9,"timestamp":1700000900,"group":"🧠 Smart","bucket":"github.com","rawHost":"github.com","network":"tcp","selected":"HK-01","reason":"initial"}]}"""),
                        ("GET", var p) when p.StartsWith("/smart/decisions", StringComparison.Ordinal) =>
                            ("200 OK", """{"groups":[{"name":"🧠 Smart","now":"HK-01"}],"decisions":[{"sequence":9,"timestamp":1700000900,"group":"🧠 Smart","bucket":"github.com","selected":"HK-01","reason":"initial"}]}"""),
                        ("GET", "/halo/health") =>
                            ("200 OK", """{"status":"ok","configGeneration":2,"egressGeneration":4,"tunActive":true,"activeQuicStreams":3,"activeH2Streams":1,"activeUdpSessions":2,"udpQueueDrops":0}"""),
                        ("GET", "/halo/stats") =>
                            ("200 OK", """{"protocol":"halo-v1","streams":{"framed":12,"passthroughSwitches":5,"rawSpliceSwitches":4,"fastStreams":3,"illegalFrameRejects":0},"bytes":{"framed":4096,"passthrough":8192,"rawSplice":16384,"fastStream":2048,"wireOverhead":256,"wireToPayloadRatio":1.01}}"""),
                        ("GET", "/halo/carriers") =>
                            ("200 OK", """{"totalDials":10,"carriers":[{"carrier":"quic","dials":7,"ok":7,"poolHits":5,"activeStreams":3}]}"""),
                        ("GET", "/halo/performance") =>
                            ("200 OK", """{"quicDial":{"count":7,"p50Ms":32.5,"p95Ms":64.0,"p99Ms":81.0},"quicZeroRttAccepted":4}"""),
                        _ => ("404 Not Found", "{}"),
                    };
                    await WriteHttpResponseAndDrainAsync(client, ns, statusLine, respBody, serverCts.Token);
                }
            }
        });

        try
        {
            using var api = new ClashApiClient();
            api.Configure(port, "test-secret");

            var inspect = await api.GetSmartInspectAsync(AppConstants.SmartGroup, limit: 16);
            Assert.NotNull(inspect);
            Assert.Equal("balanced", inspect!.Mode);
            Assert.Equal("", inspect.Preferred);
            Assert.Single(inspect.Members);
            Assert.Equal("HK-01", inspect.Members[0].Tag);
            Assert.Single(inspect.Buckets);
            Assert.Single(inspect.Decisions);

            var decisions = await api.GetSmartDecisionsAsync(limit: 16);
            Assert.NotNull(decisions);
            Assert.Single(decisions!.Groups);
            Assert.Single(decisions.Decisions);

            var health = await api.GetHaloHealthAsync();
            Assert.NotNull(health);
            Assert.Equal("ok", health!.Status);
            Assert.Equal(3, health.ActiveQuicStreams);

            var stats = await api.GetHaloStatsAsync();
            Assert.NotNull(stats?.Streams);
            Assert.Equal(4, stats!.Streams!.RawSpliceSwitches);

            var carriers = await api.GetHaloCarriersAsync();
            Assert.NotNull(carriers);
            Assert.Equal(10, carriers!.TotalDials);
            Assert.Single(carriers.Carriers);

            var perf = await api.GetHaloPerformanceAsync();
            Assert.NotNull(perf?.QuicDial);
            Assert.Equal(4, perf!.QuicZeroRttAccepted);
            Assert.Equal(32.5, perf.QuicDial!.P50Ms);

            // Unpin via DELETE /proxies/{name}/smart/pin succeeds directly
            Assert.True(await api.UnpinSmartGroupAsync(AppConstants.SmartGroup));

            // Older core returning 404 on DELETE falls back to PUT {"name":""}
            deleteMode = 404;
            Assert.True(await api.UnpinSmartGroupAsync(AppConstants.SmartGroup));
            lock (requests)
            {
                Assert.Contains(requests, r => r.Method == "DELETE" && r.Path.EndsWith("/smart/pin", StringComparison.Ordinal));
                Assert.Contains(requests, r => r.Method == "PUT" && r.Body.Contains("\"name\":\"\"", StringComparison.Ordinal));
            }

            // SmartSelectionEngine projects member telemetry cleanly
            var engine = new SmartSelectionEngine();
            engine.UpdateFromKernelInspect(inspect);
            var q = engine.GetNodeQualities()["HK-01"];
            Assert.Equal("excellent", q.Level);
            Assert.Equal(88_000, q.ThroughputKbps);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public void AppStore_ScalarMutationsAndMvccExport_AvoidWriteAmplificationAndLockStalls()
    {
        var dir = Path.Combine(_tempDir, "store-opt");
        var store = new AppStore(dir);
        for (var i = 0; i < 200; i++)
        {
            store.SaveLocalRule(new LocalRuleRecord
            {
                Id = $"lr-{i}",
                Name = $"Rule {i}",
                Mode = "structured",
                MatchType = "domain_suffix",
                Values = [$"d{i}.example.com"],
                Target = "direct",
                Enabled = true
            });
        }
        store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-1",
            Name = "Sub 1",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "N1", Type = "ss", Server = "1.2.3.4", Port = 8388, Cipher = "aes-256-gcm", Password = "pw" }],
            Raw = "proxies:\n  - { name: N1, type: ss, server: 1.2.3.4, port: 8388, cipher: aes-256-gcm, password: pw }\n"
        });

        // 1. Idempotent LastRunning no-op does NOT bump StoreMutationVersion or touch disk
        store.LastRunning = true;
        var verAfterSet = store.StoreMutationVersion;
        store.LastRunning = true;
        Assert.Equal(verAfterSet, store.StoreMutationVersion);

        // 2. UpdateSettings uses TransactFast (CloneMs == 0) instead of deep-cloning 200 LocalRules
        AppStore.EnableTransactionTimingForTest = true;
        try
        {
            store.UpdateSettings(s => s.MixedPort = 7891);
            Assert.Equal(0.0, AppStore.LastTransactionTimingForTest.CloneMs);
            Assert.True(AppStore.LastTransactionTimingForTest.DiskWriteMs > 0);
        }
        finally
        {
            AppStore.EnableTransactionTimingForTest = false;
        }

        // 3. MVCC GetSubscription and ExportSnapshot hydrate outside lock and unpin cleanly
        var sub = store.GetSubscription("sub-1", includeRaw: true);
        Assert.NotNull(sub);
        Assert.Single(sub!.Nodes);
        Assert.Equal(0, store.PinnedSnapshotFileCount);

        var snap = store.ExportSnapshot();
        Assert.Single(snap.Subscriptions);
        Assert.Equal(200, snap.LocalRules.Count);
        Assert.Equal(0, store.PinnedSnapshotFileCount);
    }

    private sealed class NoOpSystemProxyBackend : ISystemProxyBackend
    {
        private readonly TestFixtures.NoOpSystemProxyBackend _inner = new();
        public ProxyRegistrySnapshot ReadSnapshot() => _inner.ReadSnapshot();
        public void ApplyProxy(string server, string bypass) => _inner.ApplyProxy(server, bypass);
        public void RestoreSnapshot(ProxyRegistrySnapshot snapshot) => _inner.RestoreSnapshot(snapshot);
        public void DisableIfServerMatches(string server) => _inner.DisableIfServerMatches(server);
    }

    private static string ResolveRepoBinDirectory() =>
        TestFixtures.FindRepoBinDirectory()
        ?? throw new DirectoryNotFoundException("Could not locate repository bin directory containing fletch\\fletch.exe.");

    private static async Task<(string Method, string Path, string Body)?> ReadHttpRequestAsync(
        NetworkStream ns, CancellationToken ct)
    {
        var buf = new byte[16384];
        var total = 0;
        var headerEnd = -1;
        while (total < buf.Length)
        {
            var n = await ns.ReadAsync(buf.AsMemory(total), ct);
            if (n <= 0) break;
            total += n;
            var cur = Encoding.UTF8.GetString(buf, 0, total);
            headerEnd = cur.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return null;
        var rawReq = Encoding.UTF8.GetString(buf, 0, total);
        var headerPart = rawReq[..headerEnd];
        var reqLines = headerPart.Split("\r\n");
        var parts = reqLines[0].Split(' ');
        if (parts.Length < 2) return null;
        var contentLen = 0;
        foreach (var line in reqLines.Skip(1))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line[15..].Trim(), out var cl))
                contentLen = cl;
        }
        var bodyStartByte = Encoding.UTF8.GetByteCount(headerPart) + 4;
        while (total - bodyStartByte < contentLen && total < buf.Length)
        {
            var n = await ns.ReadAsync(buf.AsMemory(total), ct);
            if (n <= 0) break;
            total += n;
        }
        var body = contentLen > 0 && total >= bodyStartByte + contentLen
            ? Encoding.UTF8.GetString(buf, bodyStartByte, contentLen)
            : "";
        return (parts[0], parts[1], body);
    }

    private static async Task WriteHttpResponseAndDrainAsync(
        TcpClient client, NetworkStream ns, string statusLine, string respBody, CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(respBody);
        var resp = $"HTTP/1.1 {statusLine}\r\nContent-Type: application/json\r\n" +
                   $"Content-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
        await ns.WriteAsync(Encoding.ASCII.GetBytes(resp), ct);
        if (bodyBytes.Length > 0) await ns.WriteAsync(bodyBytes, ct);
        await ns.FlushAsync(ct);
        try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
        try
        {
            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            drainCts.CancelAfter(1000);
            var drain = new byte[256];
            while (await ns.ReadAsync(drain, drainCts.Token) > 0) { }
        }
        catch { }
    }

    [Fact]
    public void SmartSelectionEngine_MapMemberQuality_MonotonyTiersAndFormatting_ZhAndEn()
    {
        // 1. Score monotony with increasing RTT and strict score-to-tier consistency
        double[] rtts = [20, 40, 80, 120, 180, 260, 380, 520, 800, 1200];
        var prevScore = 101;
        HashSet<string> seenTiers = new(StringComparer.Ordinal);
        foreach (var rtt in rtts)
        {
            var q = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
            {
                Tag = $"N-{rtt}",
                Alive = true,
                EwmaRttMs = rtt,
                Samples = 10,
                JitterMs = 5,
                FailureRate = 0,
                ThroughputKbps = 0
            });
            Assert.NotNull(q.Score);
            var sc = q.Score!.Value;
            Assert.InRange(sc, 5, 100);
            Assert.True(sc <= prevScore, $"Score should be monotonically non-increasing as RTT grows ({rtt}ms: {sc} > {prevScore}).");
            prevScore = sc;

            var expectedTier = sc >= 85 ? "excellent" : sc >= 70 ? "good" : sc >= 50 ? "fair" : "poor";
            Assert.Equal(expectedTier, q.Level);
            Assert.Equal((int)Math.Round(rtt), q.DisplayDelay);
            seenTiers.Add(q.Level);
        }
        Assert.Equal(["excellent", "fair", "good", "poor"], seenTiers.OrderBy(static x => x, StringComparer.Ordinal).ToArray());

        // 2. Monotony across failure rate, jitter, and throughput bonus
        double[] failRates = [0.0, 0.1, 0.3, 0.6, 1.0];
        prevScore = 101;
        foreach (var fr in failRates)
        {
            var q = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
            {
                Tag = "FR", Alive = true, EwmaRttMs = 60, Samples = 10, FailureRate = fr
            });
            Assert.True(q.Score!.Value <= prevScore);
            prevScore = q.Score.Value;
        }

        double[] jitters = [0, 15, 40, 90, 200];
        prevScore = 101;
        foreach (var j in jitters)
        {
            var q = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
            {
                Tag = "JT", Alive = true, EwmaRttMs = 60, Samples = 10, JitterMs = j
            });
            Assert.True(q.Score!.Value <= prevScore);
            prevScore = q.Score.Value;
        }

        double[] throughputs = [0, 5_000, 50_000, 500_000];
        var minTpScore = 0;
        foreach (var tp in throughputs)
        {
            var q = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
            {
                Tag = "TP", Alive = true, EwmaRttMs = 100, Samples = 10, ThroughputKbps = tp
            });
            Assert.True(q.Score!.Value >= minTpScore);
            minTpScore = q.Score.Value;
        }

        // 3. Offline, unprobed, UrlTestLatencyMs fallback, ConsecutiveFails >= 2 cap, and NaN safety
        var offline = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
        {
            Tag = "OFF", Alive = false, EwmaRttMs = 25, Samples = 12, ConsecutiveFails = 3
        });
        Assert.Equal("offline", offline.Level);
        Assert.Equal(0, offline.Score);
        Assert.False(offline.Alive);

        var unprobed = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
        {
            Tag = "NEW", Alive = true, Samples = 0, UrlTestLatencyMs = 0
        });
        Assert.Equal("unknown", unprobed.Level);
        Assert.Null(unprobed.Score);
        Assert.Null(unprobed.DisplayDelay);

        var urlTestOnly = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
        {
            Tag = "UT", Alive = true, Samples = 0, UrlTestLatencyMs = 85
        });
        Assert.Equal(85, urlTestOnly.DisplayDelay);
        Assert.NotNull(urlTestOnly.Score);
        Assert.Equal("excellent", urlTestOnly.Level);

        var capped = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
        {
            Tag = "FLAKY", Alive = true, EwmaRttMs = 20, Samples = 15, ThroughputKbps = 100_000, ConsecutiveFails = 2
        });
        Assert.NotNull(capped.Score);
        Assert.True(capped.Score!.Value <= 44, $"Expected ConsecutiveFails>=2 cap <= 44, got {capped.Score}.");
        Assert.Equal("poor", capped.Level);

        var nonFinite = SmartSelectionEngine.MapMemberQuality(new SmartMemberTelemetry
        {
            Tag = "NAN", Alive = true, Samples = 5, EwmaRttMs = double.NaN, UrlTestLatencyMs = 110,
            FailureRate = double.NaN, JitterMs = double.PositiveInfinity, ThroughputKbps = double.NaN, Cost = double.NaN
        });
        Assert.NotNull(nonFinite.Score);
        Assert.InRange(nonFinite.Score!.Value, 5, 100);
        Assert.Equal(0.0, nonFinite.FailureRate);
        Assert.Equal(0.0, nonFinite.JitterMs);
        Assert.Equal(0.0, nonFinite.ThroughputKbps);
        Assert.Equal(0.0, nonFinite.Cost);

        // 4. FormatQualityBadgeText (zh & en)
        Assert.Equal("", SmartSelectionEngine.FormatQualityBadgeText(null, isEn: false));
        Assert.Equal("", SmartSelectionEngine.FormatQualityBadgeText(unprobed, isEn: true));
        Assert.Equal("离线", SmartSelectionEngine.FormatQualityBadgeText(offline, isEn: false));
        Assert.Equal("Offline", SmartSelectionEngine.FormatQualityBadgeText(offline, isEn: true));
        Assert.Equal("95分 · 极佳", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "excellent", Score = 95, Alive = true }, isEn: false));
        Assert.Equal("95 · Excellent", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "excellent", Score = 95, Alive = true }, isEn: true));
        Assert.Equal("78分 · 良好", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "good", Score = 78, Alive = true }, isEn: false));
        Assert.Equal("78 · Good", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "good", Score = 78, Alive = true }, isEn: true));
        Assert.Equal("60分 · 一般", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "fair", Score = 60, Alive = true }, isEn: false));
        Assert.Equal("60 · Fair", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "fair", Score = 60, Alive = true }, isEn: true));
        Assert.Equal("32分 · 较差", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "poor", Score = 32, Alive = true }, isEn: false));
        Assert.Equal("32 · Poor", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "poor", Score = 32, Alive = true }, isEn: true));
        Assert.Equal("良好", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "good", Score = null, Alive = true }, isEn: false));
        Assert.Equal("Good", SmartSelectionEngine.FormatQualityBadgeText(
            new SmartNodeQuality { Level = "good", Score = null, Alive = true }, isEn: true));

        // 5. FormatQualityTooltip (zh & en)
        Assert.Null(SmartSelectionEngine.FormatQualityTooltip(null, isEn: false));
        Assert.Null(SmartSelectionEngine.FormatQualityTooltip(unprobed, isEn: true));

        var offTipZh = SmartSelectionEngine.FormatQualityTooltip(offline, isEn: false)!;
        var offTipEn = SmartSelectionEngine.FormatQualityTooltip(offline, isEn: true)!;
        Assert.Contains("节点当前不可达", offTipZh);
        Assert.Contains("连续失败 3 次", offTipZh);
        Assert.Contains("Node unreachable", offTipEn);
        Assert.Contains("3 consecutive failures", offTipEn);

        var richQuality = new SmartNodeQuality
        {
            Level = "excellent",
            Score = 92,
            Alive = true,
            Ewma = 42.4,
            JitterMs = 6.2,
            ThroughputKbps = 88_500,
            Samples = 10,
            FailureRate = 0.1
        };
        var richZh = SmartSelectionEngine.FormatQualityTooltip(richQuality, isEn: false)!;
        var richEn = SmartSelectionEngine.FormatQualityTooltip(richQuality, isEn: true)!;
        Assert.Contains("综合评分 92/100（极佳）", richZh);
        Assert.Contains("平滑延迟 42 ms", richZh);
        Assert.Contains("抖动 6 ms", richZh);
        Assert.Contains("测得带宽 88.5 Mbps", richZh);
        Assert.Contains("成功率 90%（10 次采样）", richZh);

        Assert.Contains("Smart Score 92/100 (Excellent)", richEn);
        Assert.Contains("Smooth RTT 42 ms", richEn);
        Assert.Contains("Jitter 6 ms", richEn);
        Assert.Contains("Bandwidth 88.5 Mbps", richEn);
        Assert.Contains("Success 90% (10 samples)", richEn);
    }

    [Fact]
    public void SmartSelectionEngine_NewestFirstDecisions_AdminUnpinFilterAndSummaries_ZhAndEn()
    {
        // Fletch 0.22.1 emits newest-first (Sequence descending) decisions
        List<SmartDecisionEntry> newestFirst =
        [
            new() { Sequence = 5, Bucket = "github.com", RawHost = "github.com", Selected = "🇭🇰 HK-01", Reason = "hedged_win" },
            new() { Sequence = 3, Bucket = "google.com", RawHost = "google.com", Selected = "🇯🇵 JP-01", Reason = "periodic" },
            new() { Sequence = 1, Bucket = "example.com", RawHost = "example.com", Selected = "🇺🇸 US-01", Reason = "initial" },
        ];
        Assert.Equal(5, SmartSelectionEngine.GetLatestDecision(newestFirst)!.Sequence);
        Assert.Equal(5, SmartSelectionEngine.GetLatestRouteDecision(newestFirst)!.Sequence);

        // Administrative * / manual_unpin at higher sequence must NOT mask real route decision
        List<SmartDecisionEntry> withAdminUnpin =
        [
            new() { Sequence = 6, Bucket = "*", RawHost = "*", Selected = "", Reason = "manual_unpin" },
            new() { Sequence = 5, Bucket = "github.com", RawHost = "github.com", Selected = "🇭🇰 HK-01", Reason = "hedged_win" },
            new() { Sequence = 1, Bucket = "old.example", RawHost = "old.example", Selected = "🇺🇸 US-01", Reason = "initial" },
        ];
        Assert.Equal(6, SmartSelectionEngine.GetLatestDecision(withAdminUnpin)!.Sequence);
        var route = SmartSelectionEngine.GetLatestRouteDecision(withAdminUnpin);
        Assert.NotNull(route);
        Assert.Equal(5, route!.Sequence);
        Assert.Equal("🇭🇰 HK-01", route.Selected);

        // Even if Selected is populated (e.g. "*"), wildcard manual_unpin is filtered out
        List<SmartDecisionEntry> onlyAdminUnpin =
        [
            new() { Sequence = 7, Bucket = "*", RawHost = "*", Selected = "*", Reason = "manual_unpin" },
            new() { Sequence = 6, Bucket = "*", RawHost = "*", Selected = "", Reason = "manual-unpin" },
        ];
        Assert.Equal(7, SmartSelectionEngine.GetLatestDecision(onlyAdminUnpin)!.Sequence);
        Assert.Null(SmartSelectionEngine.GetLatestRouteDecision(onlyAdminUnpin));

        // Null inspect formatting (classic Smart introduction restored)
        Assert.Equal("启发式流量学习引擎，毫秒级无感调度", SmartSelectionEngine.FormatStrategyCardSubtitle(isEn: false));
        Assert.Equal("Heuristic traffic-learning engine with seamless dispatch", SmartSelectionEngine.FormatStrategyCardSubtitle(isEn: true));
        Assert.Equal("", SmartSelectionEngine.FormatDashboardSmartSummary(null, isEn: false));
        Assert.Equal("", SmartSelectionEngine.FormatDashboardSmartSummary(null, isEn: true));

        // Pinned state (flag prefix stripped in dashboard summary; card keeps classic intro)
        var pinnedInspect = new SmartInspectResponse
        {
            Group = AppConstants.SmartGroup,
            Mode = "balanced",
            Preferred = "🇯🇵 JP-01",
            Decisions = withAdminUnpin
        };
        Assert.Equal("启发式流量学习引擎，毫秒级无感调度", SmartSelectionEngine.FormatStrategyCardSubtitle(isEn: false));
        Assert.Equal("Heuristic traffic-learning engine with seamless dispatch", SmartSelectionEngine.FormatStrategyCardSubtitle(isEn: true));
        Assert.Equal("智能选路：已手动固定 → JP-01", SmartSelectionEngine.FormatDashboardSmartSummary(pinnedInspect, isEn: false));
        Assert.Equal("Smart Routing: Pinned → JP-01", SmartSelectionEngine.FormatDashboardSmartSummary(pinnedInspect, isEn: true));

        // Active route state with newest-first decisions + leading admin unpin
        var activeInspect = new SmartInspectResponse
        {
            Group = AppConstants.SmartGroup,
            Mode = "latency",
            Preferred = "",
            Members = [new() { Tag = "🇭🇰 HK-01" }, new() { Tag = "🇯🇵 JP-01" }],
            Buckets =
            [
                new() { Bucket = "github.com", Selected = "🇭🇰 HK-01" },
                new() { Bucket = "google.com", Selected = "🇯🇵 JP-01" },
                new() { Bucket = "openai.com", Selected = "🇯🇵 JP-01" }
            ],
            Decisions = withAdminUnpin
        };
        Assert.Equal("启发式流量学习引擎，毫秒级无感调度",
            SmartSelectionEngine.FormatStrategyCardSubtitle(isEn: false));
        Assert.Equal("Heuristic traffic-learning engine with seamless dispatch",
            SmartSelectionEngine.FormatStrategyCardSubtitle(isEn: true));

        var activeSumZh = SmartSelectionEngine.FormatDashboardSmartSummary(activeInspect, isEn: false);
        var activeSumEn = SmartSelectionEngine.FormatDashboardSmartSummary(activeInspect, isEn: true);
        Assert.Equal("智能选路（低延迟优先）· 已分流 3 个站点 · 最近：github.com → HK-01（并发竞速胜出）", activeSumZh);
        Assert.Equal("Smart Routing (Low Latency) · 3 sites · Latest: github.com → HK-01 (Parallel race winner)", activeSumEn);
        Assert.DoesNotContain("* →", activeSumZh);
        Assert.DoesNotContain("manual_unpin", activeSumZh);
        Assert.DoesNotContain("* →", activeSumEn);
        Assert.DoesNotContain("manual_unpin", activeSumEn);

        // Idle state with ONLY admin unpin events (must never render "* → (manual_unpin)")
        var idleInspect = new SmartInspectResponse
        {
            Group = AppConstants.SmartGroup,
            Mode = "stable",
            Preferred = "",
            Members = [new() { Tag = "N1" }, new() { Tag = "N2" }, new() { Tag = "N3" }, new() { Tag = "N4" }],
            Buckets = [],
            Decisions = onlyAdminUnpin
        };
        Assert.Equal("启发式流量学习引擎，毫秒级无感调度",
            SmartSelectionEngine.FormatStrategyCardSubtitle(isEn: false));
        Assert.Equal("Heuristic traffic-learning engine with seamless dispatch",
            SmartSelectionEngine.FormatStrategyCardSubtitle(isEn: true));

        var idleSumZh = SmartSelectionEngine.FormatDashboardSmartSummary(idleInspect, isEn: false);
        var idleSumEn = SmartSelectionEngine.FormatDashboardSmartSummary(idleInspect, isEn: true);
        Assert.Equal("智能选路（稳定性优先）· 监控 4 个节点，按站点自动择优", idleSumZh);
        Assert.Equal("Smart Routing (Stability First) · Monitoring 4 nodes", idleSumEn);
        Assert.DoesNotContain("* →", idleSumZh);
        Assert.DoesNotContain("manual_unpin", idleSumZh);
        Assert.DoesNotContain("* →", idleSumEn);
        Assert.DoesNotContain("manual_unpin", idleSumEn);
    }

    [Fact]
    public void SmartSelectionEngine_ReasonModeTranslations_AndI18nCompleteness()
    {
        (string? Token, string ExpectedZh, string ExpectedEn)[] reasonCases =
        [
            (null, "智能调度", "Auto-routed"),
            ("", "智能调度", "Auto-routed"),
            ("initial", "初始选路", "Initial route"),
            ("cold_start", "初始选路", "Initial route"),
            ("periodic", "自动择优", "Auto-optimized"),
            ("better_cost", "自动择优", "Auto-optimized"),
            ("hedged_win", "并发竞速胜出", "Parallel race winner"),
            ("fast_fallback", "并发竞速胜出", "Parallel race winner"),
            ("soft_fail_latency", "高延迟自动切换", "High-latency switch"),
            ("hard_fail", "故障自动切换", "Failover on error"),
            ("relay_retry", "重试自动切换", "Retry failover"),
            ("ecmp-reroll", "负载均衡分流", "Load balanced"),
            ("ecmp_reroll", "负载均衡分流", "Load balanced"),
            ("manual_pin", "手动固定", "Manually pinned"),
            ("manual_unpin", "已恢复自动选路", "Auto-routing resumed"),
            ("probe-recovered", "节点恢复回切", "Node recovered"),
            ("probe_recovered", "节点恢复回切", "Node recovered"),
            ("ttl_expired", "路由刷新", "Route refreshed"),
            ("experimental_future_reason", "智能调度", "experimental future reason"),
        ];

        foreach (var (token, expectedZh, expectedEn) in reasonCases)
        {
            var zh = SmartSelectionEngine.FormatDecisionReason(token, isEn: false);
            var en = SmartSelectionEngine.FormatDecisionReason(token, isEn: true);
            Assert.Equal(expectedZh, zh);
            Assert.Equal(expectedEn, en);
            Assert.DoesNotContain('_', zh);
            Assert.DoesNotContain('_', en);
        }

        Assert.Equal("低延迟优先", SmartSelectionEngine.FormatModeLabel("latency", isEn: false));
        Assert.Equal("Low Latency", SmartSelectionEngine.FormatModeLabel("latency", isEn: true));
        Assert.Equal("稳定性优先", SmartSelectionEngine.FormatModeLabel("stable", isEn: false));
        Assert.Equal("Stability First", SmartSelectionEngine.FormatModeLabel("stable", isEn: true));
        Assert.Equal("均衡选路", SmartSelectionEngine.FormatModeLabel("balanced", isEn: false));
        Assert.Equal("Balanced", SmartSelectionEngine.FormatModeLabel("balanced", isEn: true));
        Assert.Equal("均衡选路", SmartSelectionEngine.FormatModeLabel(null, isEn: false));
        Assert.Equal("Balanced", SmartSelectionEngine.FormatModeLabel("unknown", isEn: true));

        (string Key, string ExpectedZh, string ExpectedEn)[] requiredI18n =
        [
            ("quality.excellent", "极佳", "Excellent"),
            ("quality.good", "稳定", "Stable"),
            ("quality.fair", "一般", "Fair"),
            ("quality.poor", "较差", "Poor"),
            ("quality.offline", "离线", "Offline"),
            ("tools.mainConfig", "主配置编辑器", "Main Config Editor"),
        ];
        foreach (var (key, expectedZh, expectedEn) in requiredI18n)
        {
            var zh = I18n.T(key, "zh");
            var en = I18n.T(key, "en");
            Assert.NotEqual(key, zh);
            Assert.NotEqual(key, en);
            Assert.Equal(expectedZh, zh);
            Assert.Equal(expectedEn, en);
        }
    }

    [Fact]
    public void HaloLatencyBucketStats_DartJsonContext_DeserializesSamplesAndLegacyCount()
    {
        const string payload = """
            {
              "quicDial": {
                "samples": 42,
                "avgMs": 12.1,
                "maxMs": 28.5,
                "p50Ms": 11.4,
                "p95Ms": 21.0,
                "p99Ms": 25.0,
                "p999Ms": 28.5
              },
              "h2Dial": {
                "count": 17,
                "p50Ms": 18.0,
                "p95Ms": 30.0,
                "p99Ms": 45.0
              },
              "tcpSpliceDial": {
                "samples": 9,
                "count": 3,
                "p50Ms": 5.2
              },
              "serverAuth": {},
              "quicZeroRttAccepted": 11
            }
            """;

        var perf = JsonSerializer.Deserialize(payload, DartJsonContext.Default.HaloPerformanceResponse);
        Assert.NotNull(perf);
        Assert.Equal(11, perf!.QuicZeroRttAccepted);

        Assert.NotNull(perf.QuicDial);
        Assert.Equal(42, perf.QuicDial!.Samples);
        Assert.Equal(0, perf.QuicDial.Count);
        Assert.Equal(42, perf.QuicDial.EffectiveCount);
        Assert.Equal(12.1, perf.QuicDial.AvgMs, 3);
        Assert.Equal(28.5, perf.QuicDial.MaxMs, 3);
        Assert.Equal(11.4, perf.QuicDial.P50Ms, 3);
        Assert.Equal(21.0, perf.QuicDial.P95Ms, 3);
        Assert.Equal(25.0, perf.QuicDial.P99Ms, 3);
        Assert.Equal(28.5, perf.QuicDial.P999Ms, 3);

        Assert.NotNull(perf.H2Dial);
        Assert.Equal(0, perf.H2Dial!.Samples);
        Assert.Equal(17, perf.H2Dial.Count);
        Assert.Equal(17, perf.H2Dial.EffectiveCount);

        Assert.NotNull(perf.TcpSpliceDial);
        Assert.Equal(9, perf.TcpSpliceDial!.EffectiveCount);

        Assert.NotNull(perf.ServerAuth);
        Assert.Equal(0, perf.ServerAuth!.EffectiveCount);
    }

    [Fact]
    public async Task DartController_SmartV2StartupHotReloadUnpinGuard_AndTelemetryFallbacks()
    {
        var requests = new List<(string Method, string Path, string Body)>();
        var mockPreferred = "";

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(15_000);

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                using (client)
                using (var ns = client.GetStream())
                {
                    var req = await ReadHttpRequestAsync(ns, serverCts.Token);
                    if (req == null) continue;
                    var (method, path, body) = req.Value;
                    lock (requests) requests.Add((method, path, body));

                    string statusLine;
                    string respBody;
                    if (method == "GET" && path.Contains("/smart?limit=", StringComparison.Ordinal))
                    {
                        var pref = Volatile.Read(ref mockPreferred);
                        statusLine = "200 OK";
                        respBody =
                            $$"""{"group":"🧠 Smart","mode":"balanced","preferred":"{{pref}}","egressGeneration":2,""" +
                            """ "members":[{"tag":"HK-01","alive":true,"ewmaRttMs":44.6,"samples":8}],"buckets":[],"decisions":[]}""";
                    }
                    else if (method == "DELETE" && path.EndsWith("/smart/pin", StringComparison.Ordinal))
                    {
                        Volatile.Write(ref mockPreferred, "");
                        statusLine = "204 No Content";
                        respBody = "";
                    }
                    else if (method == "PUT" && path.StartsWith("/proxies/", StringComparison.Ordinal))
                    {
                        statusLine = "204 No Content";
                        respBody = "";
                    }
                    else
                    {
                        statusLine = "404 Not Found";
                        respBody = "{}";
                    }
                    await WriteHttpResponseAndDrainAsync(client, ns, statusLine, respBody, serverCts.Token);
                }
            }
        });

        try
        {
            var dir = Path.Combine(_tempDir, "ctrl-smart-unpin");
            var noBin = Path.Combine(_tempDir, "no-bin-smart");
            Directory.CreateDirectory(noBin);

            using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new NoOpSystemProxyBackend());
            ctrl.Store.UpdateSettings(s =>
            {
                s.ClashApiPort = port;
                s.AutoSetSystemProxy = false;
            });
            List<ProxyNode> nodes =
            [
                new() { Name = "HK-01", Type = "socks5", Server = "127.0.0.1", Port = 1081 },
                new() { Name = "JP-01", Type = "socks5", Server = "127.0.0.1", Port = 1082 },
                new() { Name = "SG-01", Type = "socks5", Server = "127.0.0.1", Port = 1083 },
            ];
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-smart",
                Name = "SmartSub",
                Format = "clash",
                Nodes = nodes
            }, makeActiveIfNone: true);
            ctrl.Store.SelectedNode = AppConstants.SmartGroup;
            ctrl.Store.SetNodeOverride(null);
            ctrl.SetBackgroundDeepSleep(true);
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

            // 1. Startup with pin == null and Preferred == "": DELETE .../smart/pin MUST NOT be called
            Volatile.Write(ref mockPreferred, "");
            await ctrl.StartCoreAsync();
            lock (requests)
            {
                Assert.Contains(requests, r => r.Method == "GET" && r.Path.Contains("/smart?limit=", StringComparison.Ordinal));
                Assert.DoesNotContain(requests, r => r.Method == "DELETE" && r.Path.EndsWith("/smart/pin", StringComparison.Ordinal));
                Assert.DoesNotContain(requests, r => r.Method == "PUT" && r.Body.Contains("\"name\":\"\"", StringComparison.Ordinal));
                requests.Clear();
            }

            // 2. Hot-reload with pin == null and Preferred == "": DELETE .../smart/pin MUST NOT be called
            await ctrl.RestartCoreIfRunningAsync();
            lock (requests)
            {
                Assert.Contains(requests, r => r.Method == "GET" && r.Path.Contains("/smart?limit=", StringComparison.Ordinal));
                Assert.DoesNotContain(requests, r => r.Method == "DELETE" && r.Path.EndsWith("/smart/pin", StringComparison.Ordinal));
                requests.Clear();
            }

            // 3. Hot-reload with pin == null and stale kernel Preferred == "HK-01": DELETE .../smart/pin MUST be called
            Volatile.Write(ref mockPreferred, "HK-01");
            await ctrl.RestartCoreIfRunningAsync();
            lock (requests)
            {
                Assert.Equal(1, requests.Count(r => r.Method == "DELETE" && r.Path.EndsWith("/smart/pin", StringComparison.Ordinal)));
                requests.Clear();
            }
            Assert.Equal("", ctrl.Smart.LatestInspect?.Preferred);

            // 4. Startup with pin == null and stale kernel Preferred == "HK-01": DELETE .../smart/pin MUST be called
            await ctrl.StopCoreAsync(rememberStopped: false);
            Volatile.Write(ref mockPreferred, "HK-01");
            await ctrl.StartCoreAsync();
            lock (requests)
            {
                Assert.Equal(1, requests.Count(r => r.Method == "DELETE" && r.Path.EndsWith("/smart/pin", StringComparison.Ordinal)));
                requests.Clear();
            }
            Assert.Equal("", ctrl.Smart.LatestInspect?.Preferred);

            // 5. GetEffectiveNodeDelay & GetAvailableNodesSummary fallback to Smart v2 telemetry
            ctrl.Api.ClearDelayCaches();
            ctrl.Smart.Reset();
            Assert.Null(ctrl.GetEffectiveNodeDelay("HK-01"));
            Assert.Equal((0, 3, false), ctrl.GetAvailableNodesSummary(nodes, running: true));

            ctrl.Smart.UpdateFromKernelInspect(new SmartInspectResponse
            {
                Group = AppConstants.SmartGroup,
                Mode = "balanced",
                Members =
                [
                    new() { Tag = "HK-01", Alive = true, EwmaRttMs = 44.6, Samples = 8 },
                    new() { Tag = "JP-01", Alive = true, Samples = 0, UrlTestLatencyMs = 82 },
                    new() { Tag = "SG-01", Alive = false, ConsecutiveFails = 3 }
                ]
            });

            Assert.False(ctrl.Api.TryGetSessionDelay("HK-01", out _));
            Assert.False(ctrl.Api.TryGetSessionDelay("JP-01", out _));
            Assert.False(ctrl.Api.TryGetSessionDelay("SG-01", out _));

            Assert.Equal(45, ctrl.GetEffectiveNodeDelay("HK-01"));
            Assert.Equal(82, ctrl.GetEffectiveNodeDelay("JP-01"));
            Assert.Null(ctrl.GetEffectiveNodeDelay("SG-01"));
            Assert.Null(ctrl.GetEffectiveNodeDelay(null));

            Assert.Equal((2, 3, true), ctrl.GetAvailableNodesSummary(nodes, running: true));
            Assert.Equal((0, 3, false), ctrl.GetAvailableNodesSummary(nodes, running: false));

            ctrl.Api.RecordSessionDelayForTest("SG-01", 120);
            Assert.Equal((3, 3, true), ctrl.GetAvailableNodesSummary(nodes, running: true));
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public void MainConfig_TemplateAndEditorText_RoundTripAndGuiSettingSync()
    {
        var zhTpl = CoreConfigBuilder.BuildMainConfigTemplate(new AppSettings { Language = "zh" });
        var enTpl = CoreConfigBuilder.BuildMainConfigTemplate(new AppSettings { Language = "en" });
        Assert.Contains("mixed-port: 7890", zhTpl);
        Assert.Contains("mixed-port: 7890", enTpl);

        var defaultSettings = new AppSettings { Language = "en" };
        Assert.Equal(enTpl, CoreConfigBuilder.BuildMainConfigEditorText(defaultSettings));

        const string customYaml = """
            # Custom top comment preserved
            mixed-port: 7890 # inline port comment
            allow-lan: true
            socks-port: 7891
            mode: rule
            log-level: info
            ipv6: false

            # Custom hosts section preserved
            hosts:
              custom.local: 10.0.0.9

            tun:
              enable: false
              device: Dart TUN
              stack: smoltcp
              mtu: 1500
              auto-route: true
              strict-route: true
              auto-detect-interface: true
              dns-hijack:
                - 'any:53'

            prepend-rules:
              - DOMAIN-SUFFIX,preserved.example,DIRECT
            """;

        var settings = new AppSettings { Language = "en" };
        CoreConfigBuilder.ValidateAndApplyMainConfigToSettings(customYaml, settings, isEn: true);
        Assert.Equal(7890, settings.MixedPort);
        Assert.Equal("rule", settings.ClashMode);
        Assert.Equal("info", settings.LogLevel);
        Assert.False(settings.EnableIpv6);
        Assert.False(settings.EnableTun);
        Assert.Equal(1500, settings.TunMtu);
        Assert.Equal("smoltcp", settings.TunStack);

        // Mutate GUI settings and verify BuildMainConfigEditorText syncs scalars in-place while preserving comments & custom sections
        settings.MixedPort = 17890;
        settings.ClashMode = "global";
        settings.LogLevel = "warn";
        settings.EnableIpv6 = true;
        settings.EnableTun = true;
        settings.TunMtu = 1400;
        settings.TunStack = "system";

        var synced = CoreConfigBuilder.BuildMainConfigEditorText(settings);
        Assert.Contains("# Custom top comment preserved", synced);
        Assert.Contains("mixed-port: 17890 # inline port comment", synced);
        Assert.Contains("allow-lan: true", synced);
        Assert.Contains("socks-port: 7891", synced);
        Assert.Contains("mode: global", synced);
        Assert.Contains("log-level: warning", synced);
        Assert.Contains("ipv6: true", synced);
        Assert.Contains("# Custom hosts section preserved", synced);
        Assert.Contains("custom.local: 10.0.0.9", synced);
        Assert.Contains("  enable: true", synced);
        Assert.Contains("  stack: system", synced);
        Assert.Contains("  mtu: 1400", synced);
        Assert.Contains("DOMAIN-SUFFIX,preserved.example,DIRECT", synced);

        var roundTripped = new AppSettings { Language = "en" };
        CoreConfigBuilder.ValidateAndApplyMainConfigToSettings(synced, roundTripped, isEn: true);
        Assert.Equal(17890, roundTripped.MixedPort);
        Assert.Equal("global", roundTripped.ClashMode);
        Assert.Equal("warn", roundTripped.LogLevel);
        Assert.True(roundTripped.EnableIpv6);
        Assert.True(roundTripped.EnableTun);
        Assert.Equal(1400, roundTripped.TunMtu);
        Assert.Equal("system", roundTripped.TunStack);
    }

    [Fact]
    public async Task MainConfig_BuildOverlayMerge_SafetyValidationAndLiveFletchCheck()
    {
        const string overlayYaml = """
            mixed-port: 7890
            allow-lan: true
            socks-port: 7891
            mode: rule
            log-level: info
            ipv6: false
            external-controller: 127.0.0.1:19999
            secret: user-supplied-secret-must-be-ignored
            sniffer:
              enable: true
              force-dns-mapping: true
              parse-pure-ip: true
              override-destination: false
              sniff:
                TLS:
                  ports:
                    - 443
            hosts:
              app.internal: 10.20.30.40
              override.internal: 10.99.0.1
            dns:
              enable: true
              ipv6: false
              enhanced-mode: fake-ip
              fake-ip-range: 198.18.0.1/16
              nameserver:
                - 223.5.5.5
              fallback:
                - 1.1.1.1
            prepend-rules:
              - DOMAIN-SUFFIX,prepend-smart.example,Smart
              - DOMAIN-SUFFIX,prepend-proxy.example,PROXY
            append-rules:
              - DOMAIN-SUFFIX,append-direct.example,DIRECT
            """;

        var settings = new AppSettings
        {
            MixedPort = 7890,
            ClashApiPort = 9090,
            UseProfileDns = true,
            UseBuiltinRules = false,
            Language = "en"
        };
        CoreConfigBuilder.ValidateAndApplyMainConfigToSettings(overlayYaml, settings, isEn: true);

        var profile = new HydratedSubscription
        {
            Id = "sub-overlay",
            Name = "OverlaySub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK-01", Type = "socks5", Server = "127.0.0.1", Port = 1080 }],
            ClashHosts = new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                ["profile-only.internal"] = ["10.1.1.1"],
                ["override.internal"] = ["10.1.1.2"]
            },
            ClashRules =
            [
                "DOMAIN-SUFFIX,profile-mid.example,PROXY",
                "MATCH,PROXY"
            ]
        };

        const string managedSecret = "dart-managed-secret-0123456789ab";
        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = settings,
            ClashApiSecret = managedSecret,
            HasGeoData = true,
            KernelSmart = true,
            KernelSmartMode = true
        });

        Assert.Contains("allow-lan: true", built.Yaml);
        Assert.Contains("socks-port: 7891", built.Yaml);
        Assert.Contains("external-controller: '127.0.0.1:9090'", built.Yaml);
        Assert.DoesNotContain("127.0.0.1:19999", built.Yaml);
        Assert.Contains($"secret: {managedSecret}", built.Yaml);
        Assert.DoesNotContain("user-supplied-secret-must-be-ignored", built.Yaml);
        Assert.Contains("override-destination: false", built.Yaml);
        Assert.Contains("app.internal: '10.20.30.40'", built.Yaml);
        Assert.Contains("override.internal: '10.99.0.1'", built.Yaml);
        Assert.Contains("profile-only.internal: '10.1.1.1'", built.Yaml);
        Assert.DoesNotContain("10.1.1.2", built.Yaml);
        Assert.Contains("223.5.5.5", built.Yaml);
        Assert.Contains("1.1.1.1", built.Yaml);

        var idxPrepSmart = built.Rules.ToList().IndexOf($"DOMAIN-SUFFIX,prepend-smart.example,{AppConstants.SmartGroup}");
        var idxPrepProxy = built.Rules.ToList().IndexOf($"DOMAIN-SUFFIX,prepend-proxy.example,{AppConstants.ProxyGroup}");
        var idxProfileMid = built.Rules.ToList().IndexOf($"DOMAIN-SUFFIX,profile-mid.example,{AppConstants.ProxyGroup}");
        var idxAppend = built.Rules.ToList().IndexOf("DOMAIN-SUFFIX,append-direct.example,DIRECT");
        var idxMatch = built.Rules.Count - 1;
        Assert.True(idxPrepSmart >= 0 && idxPrepProxy > idxPrepSmart);
        Assert.True(idxProfileMid > idxPrepProxy);
        Assert.True(idxAppend > idxProfileMid && idxAppend < idxMatch);
        Assert.StartsWith("MATCH,", built.Rules[idxMatch], StringComparison.Ordinal);

        Assert.True(ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(built.Yaml, out _, out var svcErr), svcErr);

        var binDir = ResolveRepoBinDirectory();
        var fletchExe = Path.Combine(binDir, "fletch", AppConstants.FletchBinaryName);
        Assert.True(File.Exists(fletchExe), $"Expected bundled fletch binary at {fletchExe}");

        var checkDir = Path.Combine(_tempDir, "fletch-overlay-check");
        var store = new AppStore(checkDir);
        using var core = new CoreManager(store, bundledBinDirectory: binDir);
        var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml);
        Assert.True(ok, $"fletch.exe --check failed on merged MainConfig YAML: {output}");
    }

    [Fact]
    public async Task MainConfig_RejectsUnsafeAndManagedKeys_WithoutMutatingAppStore()
    {
        var dir = Path.Combine(_tempDir, "main-cfg-reject");
        var noBin = Path.Combine(_tempDir, "no-bin-reject");
        Directory.CreateDirectory(noBin);

        using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new NoOpSystemProxyBackend());
        ctrl.Store.UpdateSettings(s =>
        {
            s.MixedPort = 7895;
            s.MainConfigYaml = null;
        });
        var initialVersion = ctrl.Store.StoreMutationVersion;

        string[] invalidConfigs =
        [
            "mixed-port: 7890\nlisteners:\n  - name: bad\n    type: mixed\n    port: 8888\n",
            "mixed-port: 7890\nexternal-ui: ./ui\n",
            "mixed-port: 7890\nexternal-controller-tls: 127.0.0.1:9443\n",
            "mixed-port: 7890\nhosts:\n  a.local: &a 10.0.0.1\n",
            "mixed-port: 7890\nhosts:\n  a.local: 10.0.0.1\n  b.local: *a\n",
            "mixed-port: 7890\nhosts:\n  <<: {}\n",
            "mixed-port: 7890\nexternal-controller: 0.0.0.0:9090\n",
            "mixed-port: 7890\nproxies:\n  - name: p1\n    type: socks5\n    server: 1.2.3.4\n    port: 1080\n",
        ];

        foreach (var badYaml in invalidConfigs)
        {
            var probeSettings = ctrl.Store.GetSettings();
            Assert.Throws<InvalidDataException>(() =>
                CoreConfigBuilder.ValidateAndApplyMainConfigToSettings(badYaml, probeSettings, isEn: true));
            Assert.Null(probeSettings.MainConfigYaml);
            Assert.Equal(7895, probeSettings.MixedPort);

            await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.SaveMainConfigYamlAsync(badYaml));
            var after = ctrl.Store.GetSettings();
            Assert.Null(after.MainConfigYaml);
            Assert.Equal(7895, after.MixedPort);
            Assert.Equal(initialVersion, ctrl.Store.StoreMutationVersion);
        }
    }

    [Fact]
    public async Task MainConfig_SaveResetLifecycle_AndBackupManifestVerifierRoundTrip()
    {
        var dir = Path.Combine(_tempDir, "main-cfg-lifecycle");
        var binDir = ResolveRepoBinDirectory();

        using var ctrl = new DartController(dir, bundledBinDirectory: binDir, proxyBackend: new NoOpSystemProxyBackend());
        Assert.Null(ctrl.GetEffectiveActiveProfileId());
        Assert.False(ctrl.HasCustomMainConfig);

        // 1. SaveMainConfigYamlAsync with 0 nodes (synthetic fallback profile + live fletch.exe --check)
        const string zeroNodeYaml = """
            mixed-port: 17892
            allow-lan: true
            mode: direct
            log-level: debug
            """;
        await ctrl.SaveMainConfigYamlAsync(zeroNodeYaml);
        Assert.True(ctrl.HasCustomMainConfig);
        var sAfterZero = ctrl.Store.GetSettings();
        Assert.Equal(17892, sAfterZero.MixedPort);
        Assert.Equal("direct", sAfterZero.ClashMode);
        Assert.Equal("debug", sAfterZero.LogLevel);
        Assert.Contains("allow-lan: true", sAfterZero.MainConfigYaml);
        Assert.Contains("mixed-port: 17892", ctrl.GetMainConfigEditorContent());

        // 2. SaveMainConfigYamlAsync with an active profile
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-main-cfg",
            Name = "MainCfgSub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Node-A", Type = "socks5", Server = "127.0.0.1", Port = 1080 }]
        }, makeActiveIfNone: true);

        const string activeProfYaml = """
            mixed-port: 17893
            allow-lan: true
            socks-port: 17894
            mode: global
            log-level: info
            prepend-rules:
              - DOMAIN-SUFFIX,saved-active.example,DIRECT
            """;
        await ctrl.SaveMainConfigYamlAsync(activeProfYaml);
        Assert.True(ctrl.HasCustomMainConfig);
        Assert.Equal(17893, ctrl.Store.GetSettings().MixedPort);
        Assert.Equal("global", ctrl.Store.GetSettings().ClashMode);

        var (_, builtWithCustom) = await ctrl.BuildCurrentConfigInternalAsync();
        Assert.Contains("mixed-port: 17893", builtWithCustom.Yaml);
        Assert.Contains("socks-port: 17894", builtWithCustom.Yaml);
        Assert.Contains("DOMAIN-SUFFIX,saved-active.example,DIRECT", builtWithCustom.Rules);

        // 3. ResetMainConfigYamlAsync restores default template while preserving synced port/mode settings
        await ctrl.ResetMainConfigYamlAsync();
        Assert.False(ctrl.HasCustomMainConfig);
        var sAfterReset = ctrl.Store.GetSettings();
        Assert.Null(sAfterReset.MainConfigYaml);
        Assert.Equal(17893, sAfterReset.MixedPort);
        Assert.Equal("global", sAfterReset.ClashMode);

        var resetEditorText = ctrl.GetMainConfigEditorContent();
        Assert.Contains("mixed-port: 17893", resetEditorText);
        Assert.Contains("mode: global", resetEditorText);
        Assert.DoesNotContain("socks-port: 17894", resetEditorText);
        Assert.DoesNotContain("saved-active.example", resetEditorText);

        // 4. BackupManifestVerifier bm1 hash verification round-trip with and without MainConfigYaml
        var snapNull = ctrl.Store.ExportSnapshot();
        Assert.Null(snapNull.Settings.MainConfigYaml);
        var expectedNull = BackupManifestVerifier.ComputeExpectedForSnapshot(snapNull);
        var fromStoreNull = BackupManifestVerifier.ComputeFromStore(ctrl.Store);
        Assert.True(fromStoreNull.PayloadFilesHealthy, fromStoreNull.FilesFailureDetail);
        Assert.NotNull(fromStoreNull.Manifest);
        Assert.Empty(BackupManifestVerifier.GetMismatchedSections(expectedNull, fromStoreNull.Manifest!, fromStoreNull.PayloadFilesHealthy));
        Assert.True(BackupManifestVerifier.TryParse(expectedNull.ToToken(), out var parsedNull));
        Assert.Equal(expectedNull, parsedNull);

        // Whitespace-only MainConfigYaml must produce identical bm1 hash to null
        var snapBlank = ctrl.Store.ExportSnapshot();
        snapBlank.Settings.MainConfigYaml = "   \n\t  ";
        var expectedBlank = BackupManifestVerifier.ComputeExpectedForSnapshot(snapBlank);
        Assert.Equal(expectedNull.ToToken(), expectedBlank.ToToken());

        // Set MainConfigYaml and verify distinct bm1 hash + full backup/restore round-trip
        await ctrl.SaveMainConfigYamlAsync(activeProfYaml);
        var snapWithMain = ctrl.Store.ExportSnapshot();
        var expectedWithMain = BackupManifestVerifier.ComputeExpectedForSnapshot(snapWithMain);
        var fromStoreWithMain = BackupManifestVerifier.ComputeFromStore(ctrl.Store);
        Assert.True(fromStoreWithMain.PayloadFilesHealthy, fromStoreWithMain.FilesFailureDetail);
        Assert.NotNull(fromStoreWithMain.Manifest);
        Assert.Empty(BackupManifestVerifier.GetMismatchedSections(
            expectedWithMain, fromStoreWithMain.Manifest!, fromStoreWithMain.PayloadFilesHealthy));
        Assert.NotEqual(expectedNull.Settings, expectedWithMain.Settings);
        Assert.NotEqual(expectedNull.ToToken(), expectedWithMain.ToToken());

        var backupPath = Path.Combine(_tempDir, "main-cfg-backup.json");
        ctrl.Backups.ExportBackup(backupPath);

        await ctrl.ResetMainConfigYamlAsync();
        Assert.False(ctrl.HasCustomMainConfig);
        var afterResetManifest = BackupManifestVerifier.ComputeFromStore(ctrl.Store);
        Assert.Equal(expectedNull.ToToken(), afterResetManifest.Manifest!.ToToken());

        var summary = ctrl.Backups.SelectBackupFile(backupPath);
        ctrl.Backups.RestoreSelectedBackup(summary.Token);
        var afterRestoreManifest = BackupManifestVerifier.ComputeFromStore(ctrl.Store);
        Assert.True(afterRestoreManifest.PayloadFilesHealthy, afterRestoreManifest.FilesFailureDetail);
        Assert.Equal(expectedWithMain.ToToken(), afterRestoreManifest.Manifest!.ToToken());
        Assert.Equal(snapWithMain.Settings.MainConfigYaml, ctrl.Store.GetSettings().MainConfigYaml);
    }

    [Fact]
    public void PooledBufferWriter_EliminatesThreadStaticBuffers_ZeroesSecretsOnDispose_AndIsThreadSafe()
    {
        // 1. Reflection audit: zero [ThreadStatic] ArrayBufferWriter/PooledBufferWriter/array buffers remain in Dart.Core
        const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var type in typeof(CoreConfigBuilder).Assembly.GetTypes())
        {
            foreach (var field in type.GetFields(StaticFlags))
            {
                if (field.GetCustomAttribute<ThreadStaticAttribute>() is null) continue;
                var ft = field.FieldType;
                var genericDef = ft.IsGenericType ? ft.GetGenericTypeDefinition() : null;
                Assert.False(
                    genericDef == typeof(ArrayBufferWriter<>) || genericDef == typeof(PooledBufferWriter<>) || ft.IsArray,
                    $"Unexpected [ThreadStatic] buffer field {type.FullName}.{field.Name} ({ft.Name}).");
            }
        }

        // 2. Direct PooledBufferWriter<T> behavior: secret zeroing, multi-step growth, disposal, and oversize fallback
        const string secret = "secret: my-api-secret-token-9876543210";
        char[]? rentedBacking;
        var writer = new PooledBufferWriter<char>(256);
        writer.Write(secret.AsSpan());
        Assert.Equal(secret, new string(writer.WrittenSpan));
        rentedBacking = writer.UnsafeBufferForTest;
        Assert.NotNull(rentedBacking);
        writer.Dispose();
        Assert.Equal(0, writer.Capacity);
        Assert.True(rentedBacking!.AsSpan(0, secret.Length).IndexOfAnyExcept('\0') < 0,
            "Written prefix must be cleared before returning pooled buffer to ArrayPool.");
        Assert.Throws<ObjectDisposedException>(() => _ = writer.WrittenSpan.Length);
        Assert.Throws<ObjectDisposedException>(() => _ = writer.GetSpan(1));
        Assert.Throws<ObjectDisposedException>(() => writer.Advance(0));

        using (var growWriter = new PooledBufferWriter<char>(256))
        {
            var expected = new StringBuilder();
            for (var i = 0; i < 64; i++)
            {
                var chunk = $"line-{i:D3}-abcdefghijklmnopqrstuvwxyz0123456789\n";
                if (i % 2 == 0)
                {
                    growWriter.Write(chunk.AsSpan());
                }
                else
                {
                    var dst = growWriter.GetSpan(chunk.Length);
                    chunk.AsSpan().CopyTo(dst);
                    growWriter.Advance(chunk.Length);
                }
                expected.Append(chunk);
            }
            Assert.Equal(expected.ToString(), new string(growWriter.WrittenSpan));
            Assert.Throws<InvalidOperationException>(() => growWriter.Advance(-1));
            Assert.Throws<InvalidOperationException>(() => growWriter.Advance(growWriter.FreeCapacity + 1));
            growWriter.ResetWrittenCount();
            Assert.Equal(0, growWriter.WrittenCount);
        }

        using (var largeWriter = new PooledBufferWriter<byte>(PooledBufferWriter<byte>.MaxPooledElements + 16))
        {
            largeWriter.Write("oversize-ok"u8);
            Assert.Equal("oversize-ok", Encoding.UTF8.GetString(largeWriter.WrittenSpan));
        }

        // 3. Multi-threaded concurrency across ClashYamlParser, CoreConfigBuilder (incl. MainConfig), and ModelFingerprints
        const string clashYaml = """
            mixed-port: 7890
            hosts:
              corp.internal: 10.10.0.5
            dns:
              enable: true
              nameserver: [223.5.5.5, https://1.1.1.1/dns-query]
            proxies:
              - { name: "HK-VLESS", type: vless, server: hk.example.com, port: 443, uuid: 00000000-0000-0000-0000-000000000001, tls: true, servername: hk.example.com }
              - { name: "JP-Trojan", type: trojan, server: jp.example.com, port: 443, password: pw-secret, sni: jp.example.com }
              - { name: "SG-SS", type: ss, server: sg.example.com, port: 8388, cipher: aes-256-gcm, password: ss-secret }
            proxy-groups:
              - name: Main
                type: select
                proxies: [HK-VLESS, JP-Trojan, SG-SS, DIRECT]
            rules:
              - DOMAIN-SUFFIX,corp.internal,DIRECT
              - IP-CIDR,198.51.100.0/24,Main,no-resolve
              - MATCH,Main
            """;
        const string mainCfg = """
            mixed-port: 17890
            mode: rule
            log-level: info
            ipv6: false
            prepend-rules:
              - DOMAIN,priority.example,DIRECT
            """;

        const int ThreadCount = 8;
        var outputs = new (string Yaml, int Nodes, int Rules, string Hash)[ThreadCount];
        var errors = new Exception?[ThreadCount];
        using var startGate = new ManualResetEventSlim(false);
        var threads = new Thread[ThreadCount];
        for (var t = 0; t < ThreadCount; t++)
        {
            var idx = t;
            threads[t] = new Thread(() =>
            {
                try
                {
                    startGate.Wait();
                    (string Yaml, int Nodes, int Rules, string Hash) last = default;
                    for (var iter = 0; iter < 5; iter++)
                    {
                        var parsed = ClashYamlParser.Parse(clashYaml);
                        var sub = new HydratedSubscription
                        {
                            Id = "mt-sub",
                            Name = "MT",
                            Format = "clash",
                            Nodes = parsed.Nodes,
                            PolicyGroups = parsed.PolicyGroups,
                            ClashRules = parsed.Rules,
                            ClashHosts = parsed.Hosts,
                            ClashDns = parsed.Dns
                        };
                        var hash = ModelFingerprints.ConfigFingerprint(sub);
                        var built = CoreConfigBuilder.Build(sub, new CoreConfigBuildOptions
                        {
                            Settings = new AppSettings
                            {
                                UseBuiltinRules = false,
                                UseProfileDns = true,
                                MainConfigYaml = mainCfg
                            },
                            ClashApiSecret = "mt-api-secret"
                        });
                        last = (built.Yaml, parsed.Nodes.Count, built.GeneratedRules, hash);
                    }
                    outputs[idx] = last;
                }
                catch (Exception ex)
                {
                    errors[idx] = ex;
                }
            })
            { IsBackground = true };
            threads[t].Start();
        }
        startGate.Set();
        foreach (var thread in threads) Assert.True(thread.Join(TimeSpan.FromSeconds(15)));

        for (var t = 0; t < ThreadCount; t++)
        {
            Assert.Null(errors[t]);
            Assert.Equal(3, outputs[t].Nodes);
            Assert.True(outputs[t].Rules >= 4);
            Assert.Equal(outputs[0].Yaml, outputs[t].Yaml);
            Assert.Equal(outputs[0].Hash, outputs[t].Hash);
            Assert.Contains("DOMAIN,priority.example,DIRECT", outputs[t].Yaml);
            Assert.Contains("secret: mt-api-secret", outputs[t].Yaml);
        }
    }

    [Fact]
    public async Task OperationCoordinator_ThrowingCancellationCallback_IsolatesFaultCancelsAllSlotsAndRunsLatest()
    {
        using var ops = new OperationCoordinator();
        const string lane = "test-cancel-isolation";
        var op1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var op1CallbackRan = false;
        var op2BodyRan = false;

        var op1Task = ops.RunExclusiveAsync(lane, async ct =>
        {
            using var reg = ct.Register(() =>
            {
                op1CallbackRan = true;
                throw new InvalidOperationException("Simulated cancellation callback fault");
            });
            op1Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }, cancelInFlight: false);

        await op1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Enqueue a second slot with cancelInFlight: false so ActiveSlots holds [slot1, slot2].
        var op2Task = ops.RunExclusiveAsync(lane, _ =>
        {
            op2BodyRan = true;
            return Task.CompletedTask;
        }, cancelInFlight: false);

        // Superseding request must isolate slot1's throwing callback, still cancel slot2, and complete cleanly.
        var latestResult = await ops.RunLatestAsync(lane, _ => Task.FromResult("latest-ok"))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("latest-ok", latestResult);
        Assert.True(op1CallbackRan);
        Assert.False(op2BodyRan);
        await Assert.ThrowsAsync<OperationSupersededException>(() => op1Task);
        await Assert.ThrowsAsync<OperationSupersededException>(() => op2Task);
        Assert.False(ops.IsLaneBusy(lane));
    }

    [Fact]
    public void Win32Native_WtsAndSessionConstants_MatchWin32Abi()
    {
        Assert.Equal(0x02B1u, Win32Native.WM_WTSSESSION_CHANGE);
        Assert.Equal(0x0215u, Win32Native.WM_CAPTURECHANGED);
        Assert.Equal(0x1000, Win32Native.SM_REMOTESESSION);
        Assert.Equal(0u, Win32Native.NOTIFY_FOR_THIS_SESSION);
        Assert.Equal((nuint)0x1, Win32Native.WTS_CONSOLE_CONNECT);
        Assert.Equal((nuint)0x2, Win32Native.WTS_CONSOLE_DISCONNECT);
        Assert.Equal((nuint)0x3, Win32Native.WTS_REMOTE_CONNECT);
        Assert.Equal((nuint)0x4, Win32Native.WTS_REMOTE_DISCONNECT);
        Assert.Equal((nuint)0x7, Win32Native.WTS_SESSION_LOCK);
        Assert.Equal((nuint)0x8, Win32Native.WTS_SESSION_UNLOCK);
    }

    private static byte[] BuildValidFgdStub(ulong buildUnixSec = 1_700_001_000UL)
    {
        var bytes = new byte[64];
        "FGD\x01"u8.CopyTo(bytes);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32, 8), (ulong)bytes.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(40, 8), buildUnixSec);
        return bytes;
    }

    [Fact]
    public async Task UpdateService_BackgroundGeoUpdate_CancelInFlightFalse_DoesNotSupersedeActiveLifecycleOperation()
    {
        var dir = Path.Combine(_tempDir, "bg-geo-no-supersede");
        var noBin = Path.Combine(dir, "no-bin");
        Directory.CreateDirectory(noBin);

        using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new NoOpSystemProxyBackend());
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "en";
            s.ClashApiPort = 49151;
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
        });
        ctrl.SetBackgroundDeepSleep(true);
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-bg-geo",
            Name = "BgGeoSub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "G1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
        }, makeActiveIfNone: true);
        Directory.CreateDirectory(ctrl.Core.CoreDataDirectory);
        File.WriteAllBytes(ctrl.Core.FletchGeoDataPath, BuildValidFgdStub());

        // Part 1: Background geo update (cancelInFlight: false) must wait politely without cancelling active lifecycle work.
        var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseActive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeWasCancelled = false;

        var activeTask = ctrl.Runtime.RunLifecycleAsync(async opCt =>
        {
            using var _ = opCt.Register(() => Volatile.Write(ref activeWasCancelled, true));
            activeEntered.TrySetResult();
            await releaseActive.Task;
            opCt.ThrowIfCancellationRequested();
        });
        await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var geoHookEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var geoEnteredLane = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var geoSawInLane = false;

        ctrl.Updates.UpdateGeoDataTestHook = async (beforeCommitAsync, _) =>
        {
            geoHookEntered.TrySetResult();
            Assert.False(ctrl.Runtime.IsInLifecycleLane);
            await beforeCommitAsync!();
            geoSawInLane = ctrl.Runtime.IsInLifecycleLane;
            geoEnteredLane.TrySetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ctrl.Runtime.RunLifecycleAsync(_ => Task.CompletedTask));
        };

        var bgGeoTask = ctrl.UpdateGeoDataSafelyAsync(progress: null, ct: default, cancelInFlight: false);
        await geoHookEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);

        Assert.False(Volatile.Read(ref activeWasCancelled));
        Assert.False(geoEnteredLane.Task.IsCompleted);

        releaseActive.TrySetResult();
        await activeTask.WaitAsync(TimeSpan.FromSeconds(5));
        await bgGeoTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(geoEnteredLane.Task.IsCompletedSuccessfully);
        Assert.True(geoSawInLane);
        Assert.Equal(1, ctrl.Runtime.ReentrancyViolationCount);
        Assert.False(ctrl.Runtime.IsInLifecycleLane);
        Assert.False(ctrl.Runtime.IsLifecycleBusy);

        // Part 2: Guard token propagates into StartCoreUnlockedAsync so a user lifecycle click cancels it promptly.
        var startCount = 0;
        var restartEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restartSawInLane = false;
        var restartWasCancelled = false;

        ctrl.Runtime.StartCoreTestHook = async (_, startCt) =>
        {
            if (Interlocked.Increment(ref startCount) == 1)
            {
                ctrl.Runtime.ForceCoreRunningForTest = true;
                return;
            }
            restartSawInLane = ctrl.Runtime.IsInLifecycleLane;
            restartEntered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, startCt); }
            catch (OperationCanceledException)
            {
                Volatile.Write(ref restartWasCancelled, true);
                throw;
            }
        };
        ctrl.Runtime.StopCoreTestHook = () =>
        {
            ctrl.Runtime.ForceCoreRunningForTest = false;
            return Task.CompletedTask;
        };

        await ctrl.StartCoreAsync();

        ctrl.Updates.UpdateGeoDataTestHook = async (beforeCommitAsync, _) =>
        {
            await beforeCommitAsync!();
        };

        var geoWithRestartTask = ctrl.UpdateGeoDataSafelyAsync(progress: null, ct: default, cancelInFlight: false);
        await restartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var userOpRan = false;
        var userOpTask = ctrl.Runtime.RunLifecycleAsync(_ =>
        {
            userOpRan = true;
            return Task.CompletedTask;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            geoWithRestartTask.WaitAsync(TimeSpan.FromSeconds(5)));
        await userOpTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(restartSawInLane);
        Assert.True(Volatile.Read(ref restartWasCancelled));
        Assert.True(userOpRan);
        Assert.False(ctrl.Runtime.IsInLifecycleLane);
        Assert.False(ctrl.Runtime.IsLifecycleBusy);
        ctrl.Runtime.ForceCoreRunningForTest = false;
    }

    [Fact]
    public async Task BackgroundDeepSleep_HiddenStartupAndFailedRefresh_RequestMemoryReclaimWithoutForegroundLoops()
    {
        var sawTrafficRequest = 0;
        var sawConnectionsRequest = 0;

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(15_000);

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
                    using (var ns = client.GetStream())
                    {
                        var req = await ReadHttpRequestAsync(ns, serverCts.Token);
                        if (req == null) return;
                        var (method, path, _) = req.Value;

                        if (method == "GET" && path == "/traffic")
                        {
                            Interlocked.Increment(ref sawTrafficRequest);
                            var hdr = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\n\r\n"u8.ToArray();
                            await ns.WriteAsync(hdr, serverCts.Token);
                            var line = "{\"up\":128,\"down\":256}\n"u8.ToArray();
                            for (var i = 0; i < 25 && !serverCts.IsCancellationRequested; i++)
                            {
                                try
                                {
                                    await ns.WriteAsync(line, serverCts.Token);
                                    await ns.FlushAsync(serverCts.Token);
                                    await Task.Delay(200, serverCts.Token);
                                }
                                catch { break; }
                            }
                            return;
                        }

                        string statusLine;
                        string respBody;
                        if (method == "GET" && path == "/connections")
                        {
                            Interlocked.Increment(ref sawConnectionsRequest);
                            statusLine = "200 OK";
                            respBody = "{}";
                        }
                        else if (method == "GET" && path.Contains("/smart?limit=", StringComparison.Ordinal))
                        {
                            statusLine = "200 OK";
                            respBody = """{"group":"🧠 Smart","mode":"balanced","preferred":"","egressGeneration":1,"members":[],"buckets":[],"decisions":[]}""";
                        }
                        else if (path is "/fail-sub" or "/fail-crs")
                        {
                            statusLine = "500 Internal Server Error";
                            respBody = "simulated-failure";
                        }
                        else
                        {
                            statusLine = "204 No Content";
                            respBody = "";
                        }

                        await WriteHttpResponseAndDrainAsync(client, ns, statusLine, respBody, serverCts.Token);
                    }
                });
            }
        });

        try
        {
            var dir = Path.Combine(_tempDir, "bg-deepsleep-reclaim");
            var noBin = Path.Combine(dir, "no-bin");
            Directory.CreateDirectory(noBin);

            using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new NoOpSystemProxyBackend());
            ctrl.Store.UpdateSettings(s =>
            {
                s.ClashApiPort = port;
                s.AutoSetSystemProxy = false;
                s.EnableTun = false;
            });
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-fail",
                Name = "FailSub",
                Url = $"http://127.0.0.1:{port}/fail-sub",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "HK-01", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);
            ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "crs-fail",
                Name = "FailCrs",
                Url = $"http://127.0.0.1:{port}/fail-crs",
                Target = AppConstants.ProxyGroup,
                Enabled = true
            });

            // Simulate hidden tray startup: enter deep sleep BEFORE starting core or background refreshes
            ctrl.SetBackgroundDeepSleep(true);
            var reclaimCount = 0;
            var sampleTcs = new TaskCompletionSource<TrafficSample>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hoverReclaimTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.BackgroundMemoryReclaimRequested += () =>
            {
                Interlocked.Increment(ref reclaimCount);
                if (sampleTcs.Task.IsCompleted) hoverReclaimTcs.TrySetResult();
            };
            ctrl.TrafficUpdated += sample => sampleTcs.TrySetResult(sample);

            // 1. Failed subscription & remote rule-set refreshes must still trigger deep-sleep memory reclaim
            await Assert.ThrowsAnyAsync<Exception>(() => ctrl.RefreshSubscriptionAsync("sub-fail"));
            Assert.True(Volatile.Read(ref reclaimCount) >= 1);

            Interlocked.Exchange(ref reclaimCount, 0);
            await Assert.ThrowsAnyAsync<Exception>(() => ctrl.RefreshRemoteRuleSetAsync("crs-fail"));
            Assert.True(Volatile.Read(ref reclaimCount) >= 1);

            // 2. Starting core while already in deep sleep must NOT open /traffic or /connections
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

            await ctrl.StartCoreAsync();
            await Task.Delay(200);
            Assert.Equal(0, Volatile.Read(ref sawTrafficRequest));
            Assert.Equal(0, Volatile.Read(ref sawConnectionsRequest));

            // 3. Tray hover pulse streams /traffic without /connections and reclaims memory when pulse expires
            ctrl.PulseTrafficStreamForTrayHover(1_000);
            var sample = await sampleTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(128, sample.Up);
            Assert.Equal(256, sample.Down);
            await hoverReclaimTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(Volatile.Read(ref sawTrafficRequest) >= 1);
            Assert.Equal(0, Volatile.Read(ref sawConnectionsRequest));

            await ctrl.StopCoreAsync(rememberStopped: false);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task ControlPipeServer_SecurityAndPermissions_EnforcesDaclRedactsSecretsSupportsDryRunAndTunGuard()
    {
        // 1. Named Pipe DACL must grant current user SID and NEVER grant BuiltinUsers, Everyone, or Anonymous
        if (OperatingSystem.IsWindows())
        {
            var curSid = WindowsIdentity.GetCurrent().User!;
            var sec = ControlPipeServer.BuildControlPipeSecurity(curSid.Value);
            var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                .Cast<System.IO.Pipes.PipeAccessRule>()
                .ToList();
            var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var worldSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            var anonSid = new SecurityIdentifier(WellKnownSidType.AnonymousSid, null);

            Assert.Contains(rules, r => r.IdentityReference.Equals(curSid) && r.AccessControlType == AccessControlType.Allow);
            Assert.DoesNotContain(rules, r => r.IdentityReference.Equals(usersSid));
            Assert.DoesNotContain(rules, r => r.IdentityReference.Equals(worldSid));
            Assert.DoesNotContain(rules, r => r.IdentityReference.Equals(anonSid));
        }

        var dir = Path.Combine(_tempDir, "ctrl-pipe-perms");
        var noBin = Path.Combine(dir, "no-bin");
        Directory.CreateDirectory(noBin);

        using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new NoOpSystemProxyBackend());
        const string secretUrl = "https://airport.example.invalid/sub?token=SUPER_SECRET_SUB_TOKEN_999";
        const string secretPass = "ULTRA_SECRET_NODE_PASS_777";
        const string secretUuid = "12345678-1234-1234-1234-123456789abc";
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-sec",
            Name = "ProdAirport",
            Url = secretUrl,
            Format = "clash",
            Nodes =
            [
                new ProxyNode
                {
                    Name = "🇭🇰 HK-01",
                    Type = "vless",
                    Server = "secret-entry.airport.invalid",
                    Port = 44321,
                    Uuid = secretUuid,
                    Password = secretPass
                },
                new ProxyNode
                {
                    Name = "🇯🇵 JP-01",
                    Type = "trojan",
                    Server = "jp-entry.airport.invalid",
                    Port = 44322,
                    Password = secretPass
                }
            ]
        }, makeActiveIfNone: true);
        ctrl.Core.AppendGuiLog($"Testing secret redaction token={secretPass} url={secretUrl} uuid={secretUuid}");

        // 2. Mode "off" blocks everything
        ctrl.Store.UpdateSettings(s => s.ControlMode = ControlConstants.ModeOff);
        var offResp = await ctrl.ControlServer.DispatchRequestAsync(new() { Id = "1", Method = "get_status" }, default);
        Assert.False(offResp.Ok);
        Assert.Equal("control_disabled", offResp.ErrorCode);

        // 3. Mode "readonly" allows diagnostics, strips ALL secrets/IPs, and blocks mutations
        ctrl.Store.UpdateSettings(s => s.ControlMode = ControlConstants.ModeReadOnly);
        var statusResp = await ctrl.ControlServer.DispatchRequestAsync(new() { Id = "2", Method = "get_status" }, default);
        Assert.True(statusResp.Ok);
        Assert.Equal("ProdAirport", statusResp.Data!.Status!.ActiveProfileName);
        var statusJson = JsonSerializer.Serialize(statusResp, DartJsonContext.Default.ControlRpcResponse);
        Assert.DoesNotContain(secretUrl, statusJson);
        Assert.DoesNotContain("SUPER_SECRET_SUB_TOKEN_999", statusJson);

        var nodesResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "3", Method = "list_nodes", Params = new() { Region = "HK" } }, default);
        Assert.True(nodesResp.Ok);
        Assert.Single(nodesResp.Data!.NodeList!.Nodes);
        Assert.Equal("🇭🇰 HK-01", nodesResp.Data.NodeList.Nodes[0].Name);
        var nodesJson = JsonSerializer.Serialize(nodesResp, DartJsonContext.Default.ControlRpcResponse);
        Assert.DoesNotContain("secret-entry.airport.invalid", nodesJson);
        Assert.DoesNotContain("44321", nodesJson);
        Assert.DoesNotContain(secretUuid, nodesJson);
        Assert.DoesNotContain(secretPass, nodesJson);

        var ctxResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "4", Method = "query_traffic_context", Params = new() { Limit = 10 } }, default);
        Assert.True(ctxResp.Ok);
        var ctxJson = JsonSerializer.Serialize(ctxResp, DartJsonContext.Default.ControlRpcResponse);
        Assert.DoesNotContain(secretUrl, ctxJson);
        Assert.DoesNotContain(secretPass, ctxJson);
        Assert.DoesNotContain(secretUuid, ctxJson);

        foreach (var mutMethod in new[] { "select_node", "switch_mode", "manage_rule", "toggle_tun", "flush_runtime" })
        {
            var denied = await ctrl.ControlServer.DispatchRequestAsync(new() { Id = "deny", Method = mutMethod }, default);
            Assert.False(denied.Ok);
            Assert.Equal("permission_denied", denied.ErrorCode);
        }

        // 4. Mode "readwrite" supports dry_run preview, live mutations, outbound allowlist, and TUN elevation guard
        ctrl.Store.UpdateSettings(s => s.ControlMode = ControlConstants.ModeReadWrite);
        var dryMode = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "5", Method = "switch_mode", Params = new() { Mode = "global", DryRun = true } }, default);
        Assert.True(dryMode.Ok);
        Assert.True(dryMode.Data!.Mutation!.DryRun);
        Assert.False(dryMode.Data.Mutation.Applied);
        Assert.Equal("rule", ctrl.Store.CurrentClashMode);

        var applyMode = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "6", Method = "switch_mode", Params = new() { Mode = "global", DryRun = false } }, default);
        Assert.True(applyMode.Ok);
        Assert.True(applyMode.Data!.Mutation!.Applied);
        Assert.Equal("global", ctrl.Store.CurrentClashMode);

        var badOutbound = await ctrl.ControlServer.DispatchRequestAsync(
            new()
            {
                Id = "7",
                Method = "manage_rule",
                Params = new() { Action = "add", RuleType = "DOMAIN-SUFFIX", Value = "evil.example", Outbound = "AttackerProxy" }
            }, default);
        Assert.False(badOutbound.Ok);
        Assert.Equal("invalid_params", badOutbound.ErrorCode);

        var dryRule = await ctrl.ControlServer.DispatchRequestAsync(
            new()
            {
                Id = "8",
                Method = "manage_rule",
                Params = new() { Action = "add", RuleType = "DOMAIN-SUFFIX", Value = "pypi.org", Outbound = "Proxy", DryRun = true }
            }, default);
        Assert.True(dryRule.Ok);
        Assert.Empty(ctrl.Store.ListLocalRules());

        var addRule = await ctrl.ControlServer.DispatchRequestAsync(
            new()
            {
                Id = "9",
                Method = "manage_rule",
                Params = new() { Action = "add", RuleType = "DOMAIN-SUFFIX", Value = "pypi.org", Outbound = "Proxy" }
            }, default);
        Assert.True(addRule.Ok);
        var savedRules = ctrl.Store.ListLocalRules();
        Assert.Single(savedRules);
        Assert.Contains("pypi.org", savedRules[0].Values);

        if (!AdminService.IsAdministrator() && !ctrl.Core.CanStartTunWithoutElevation())
        {
            var tunResp = await ctrl.ControlServer.DispatchRequestAsync(
                new() { Id = "10", Method = "toggle_tun", Params = new() { Enable = true } }, default);
            Assert.False(tunResp.Ok);
            Assert.Equal("elevation_required", tunResp.ErrorCode);
            Assert.True(tunResp.Data?.Mutation?.RequiresGuiElevation);
        }

        // 5. Wire-level NDJSON stream framing & 64 KB frame size cap
        using var pipeReq = new MemoryStream(Encoding.UTF8.GetBytes("{\"id\":\"s1\",\"method\":\"ping\"}\n"));
        using var pipeResp = new MemoryStream();
        using var duplex = new DuplexTestStream(pipeReq, pipeResp);
        await ctrl.ControlServer.ServeStreamAsync(duplex, verifyCaller: null, default);
        var respLine = Encoding.UTF8.GetString(pipeResp.ToArray()).Trim();
        var decoded = JsonSerializer.Deserialize(respLine, DartJsonContext.Default.ControlRpcResponse);
        Assert.NotNull(decoded);
        Assert.True(decoded!.Ok);
        Assert.Equal("pong", decoded.Data!.Message);

        using var bigReq = new MemoryStream(Encoding.UTF8.GetBytes(new string('A', ControlConstants.MaxPipeFrameBytes + 64) + "\n"));
        using var bigResp = new MemoryStream();
        using var bigDuplex = new DuplexTestStream(bigReq, bigResp);
        await ctrl.ControlServer.ServeStreamAsync(bigDuplex, verifyCaller: null, default);
        var bigDecoded = JsonSerializer.Deserialize(
            Encoding.UTF8.GetString(bigResp.ToArray()).Trim(), DartJsonContext.Default.ControlRpcResponse);
        Assert.NotNull(bigDecoded);
        Assert.False(bigDecoded!.Ok);
        Assert.Equal("frame_too_large", bigDecoded.ErrorCode);
    }

    [Fact]
    public async Task RouteExplain_DelegatesToFletchKernelWhenSupported_EnrichesSmartV2_AndFiltersFakeIpOnFallback()
    {
        // 1. Fake-IP detection unit checks
        Assert.True(ToolboxService.IsFakeIpAddress(IPAddress.Parse("198.18.0.15")));
        Assert.True(ToolboxService.IsFakeIpAddress(IPAddress.Parse("198.19.255.1")));
        Assert.True(ToolboxService.IsFakeIpAddress(IPAddress.Parse("fc00::1")));
        Assert.False(ToolboxService.IsFakeIpAddress(IPAddress.Parse("1.1.1.1")));
        Assert.False(ToolboxService.IsFakeIpAddress(IPAddress.Parse("203.0.113.5")));

        var explainCalls = 0;
        var return404 = 0;

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(15_000);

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
                    using (var ns = client.GetStream())
                    {
                        var req = await ReadHttpRequestAsync(ns, serverCts.Token);
                        if (req == null) return;
                        var (method, path, _) = req.Value;
                        string statusLine;
                        string body;
                        if (method == "POST" && path == "/fletch/route/explain")
                        {
                            Interlocked.Increment(ref explainCalls);
                            if (Volatile.Read(ref return404) != 0)
                            {
                                statusLine = "404 Not Found";
                                body = "{}";
                            }
                            else
                            {
                                statusLine = "200 OK";
                                body = """{"matched_rule":"GEOSITE,github,🧠 Smart","rule_type":"GEOSITE","payload":"github","chain":["🧠 Smart","🇭🇰 HK-01"],"final_outbound":"🇭🇰 HK-01","resolved_ips":["140.82.121.4"],"dns_upstream":"https://1.1.1.1/dns-query","confidence":"exact"}""";
                            }
                        }
                        else if (method == "GET" && path == "/configs")
                        {
                            statusLine = "200 OK";
                            body = """{"mode":"rule"}""";
                        }
                        else if (method == "GET" && path == "/rules")
                        {
                            statusLine = "200 OK";
                            body = """{"rules":[{"type":"PROCESS-NAME","payload":"git.exe","proxy":"DIRECT"},{"type":"MATCH","payload":"","proxy":"🚀 Proxy"}]}""";
                        }
                        else if (method == "GET" && path == "/proxies")
                        {
                            statusLine = "200 OK";
                            body = """{"proxies":{"🚀 Proxy":{"name":"🚀 Proxy","type":"Selector","now":"🧠 Smart"}}}""";
                        }
                        else
                        {
                            statusLine = "404 Not Found";
                            body = "{}";
                        }
                        await WriteHttpResponseAndDrainAsync(client, ns, statusLine, body, serverCts.Token);
                    }
                });
            }
        });

        try
        {
            var dir = Path.Combine(_tempDir, "route-explain-kernel");
            var noBin = Path.Combine(dir, "no-bin");
            Directory.CreateDirectory(noBin);

            using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new NoOpSystemProxyBackend());
            ctrl.Store.UpdateSettings(s => { s.ClashApiPort = port; s.Language = "en"; });
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-route",
                Name = "RouteSub",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "🇭🇰 HK-01", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);
            ctrl.Api.Configure(port, "");
            ctrl.Toolbox.IsCoreRunningOverride = () => true;
            ctrl.Runtime.ForceCoreRunningForTest = true;
            ctrl.Smart.UpdateFromKernelInspect(new SmartInspectResponse
            {
                Group = AppConstants.SmartGroup,
                Mode = "latency",
                Members = [new() { Tag = "🇭🇰 HK-01", Alive = true, EwmaRttMs = 38.4, JitterMs = 4.2, Samples = 12 }],
                Buckets = [new() { Bucket = "github.com", Selected = "🇭🇰 HK-01", Network = "tcp" }],
                Decisions = [new() { Sequence = 10, Bucket = "github.com", Selected = "🇭🇰 HK-01", Reason = "hedged_win" }]
            });

            // Part A: Kernel /fletch/route/explain supported -> exact kernel result + Smart v2 score/reason enrichment
            var kr = await ctrl.ExplainRouteWithSmartAsync("github.com:443", "tcp", "git.exe", resolveDns: true);
            Assert.Equal("fletch-kernel", kr.Source);
            Assert.Equal("GEOSITE", kr.MatchedType);
            Assert.Equal("github", kr.MatchedPayload);
            Assert.Equal("🇭🇰 HK-01", kr.FinalOutbound);
            Assert.Equal("latency", kr.SmartMode);
            Assert.Equal("github.com", kr.SmartBucket);
            Assert.Equal("Parallel race winner", kr.SmartReason);
            Assert.NotNull(kr.SmartScore);
            Assert.Equal(38.4, kr.SmartEwmaRttMs);
            Assert.Equal(1, Volatile.Read(ref explainCalls));

            // Part B: 404 Not Found caches unsupported flag & falls back cleanly with PROCESS-NAME matching
            Volatile.Write(ref return404, 1);
            var fb1 = await ctrl.ExplainRouteWithSmartAsync("example.invalid:443", "tcp", "git.exe", resolveDns: false);
            Assert.Equal("live", fb1.Source);
            Assert.Equal("PROCESS-NAME", fb1.MatchedType);
            Assert.Equal("git.exe", fb1.MatchedPayload);
            Assert.Equal("DIRECT", fb1.FinalOutbound);
            Assert.Equal(2, Volatile.Read(ref explainCalls));

            // Second fallback call must NOT hit /fletch/route/explain again during the same core session
            var fb2 = await ctrl.ExplainRouteWithSmartAsync("example.invalid:443", "tcp", "git.exe", resolveDns: false);
            Assert.Equal("DIRECT", fb2.FinalOutbound);
            Assert.Equal(2, Volatile.Read(ref explainCalls));
            ctrl.Runtime.ForceCoreRunningForTest = false;
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task McpStdioAndCli_EndToEndProtocol_AndCliEnvironmentPathHelpers()
    {
        // 1. User PATH pure string helpers preserve %USERPROFILE% unexpanded tokens & handle trailing slashes idempotently
        const string initialPath = @"%USERPROFILE%\bin;C:\Tools\Git\cmd";
        const string dartBin = @"C:\Users\alice\AppData\Local\Dart\bin";
        Assert.False(CliEnvironmentService.IsDirectoryInPathString(initialPath, dartBin));

        var added = CliEnvironmentService.UpdatePathString(initialPath, dartBin, enable: true, out var changedAdd);
        Assert.True(changedAdd);
        Assert.Contains(@"%USERPROFILE%\bin", added);
        Assert.True(CliEnvironmentService.IsDirectoryInPathString(added, dartBin + @"\"));

        var addedAgain = CliEnvironmentService.UpdatePathString(added, dartBin, enable: true, out var changedAgain);
        Assert.False(changedAgain);
        Assert.Equal(added, addedAgain);

        var removed = CliEnvironmentService.UpdatePathString(added, dartBin, enable: false, out var changedRem);
        Assert.True(changedRem);
        Assert.Equal(initialPath, removed);

        // 2. Stable binary staging handles locked target (.new staging + promotion after unlock)
        var stageSrc = Path.Combine(_tempDir, "src-cli", "dartctl.exe");
        var stageDir = Path.Combine(_tempDir, "stable-bin");
        Directory.CreateDirectory(Path.GetDirectoryName(stageSrc)!);
        File.WriteAllBytes(stageSrc, "v1-binary-payload"u8.ToArray());

        var sync1 = CliEnvironmentService.SyncCliBinaryToStablePath(stageSrc, stageDir);
        Assert.True(sync1.Ok);
        Assert.False(sync1.StagedPending);
        Assert.True(File.Exists(sync1.TargetPath));

        File.WriteAllBytes(stageSrc, "v2-updated-binary-payload"u8.ToArray());
        using (new FileStream(sync1.TargetPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var syncLocked = CliEnvironmentService.SyncCliBinaryToStablePath(stageSrc, stageDir);
            Assert.True(syncLocked.Ok);
            Assert.True(syncLocked.StagedPending);
            Assert.True(File.Exists(sync1.TargetPath + ".new"));
        }
        Assert.True(CliEnvironmentService.TryPromotePendingCliBinary(stageDir));
        Assert.Equal("v2-updated-binary-payload", File.ReadAllText(sync1.TargetPath));

        // 3. MCP JSON / Codex TOML snippet generation & BackupManifestVerifier ControlMode compatibility
        var mcpJson = CliEnvironmentService.BuildMcpClientConfigJson(sync1.TargetPath);
        using (var mcpDoc = JsonDocument.Parse(mcpJson))
        {
            var srv = mcpDoc.RootElement.GetProperty("mcpServers").GetProperty("dart-network");
            Assert.Equal(sync1.TargetPath, srv.GetProperty("command").GetString());
            Assert.Equal("mcp", srv.GetProperty("args")[0].GetString());
        }
        var codexToml = CliEnvironmentService.BuildCodexMcpConfigToml(sync1.TargetPath);
        Assert.Contains("[mcp_servers.dart_network]", codexToml);
        Assert.Contains($"command = '{sync1.TargetPath}'", codexToml);
        Assert.Contains("args = [\"mcp\"]", codexToml);

        var quotePath = @"C:\Users\O'Connor\Dart\dartctl.exe";
        var customDir = Path.Combine(_tempDir, "custom-data");
        var codexTomlEscaped = CliEnvironmentService.BuildCodexMcpConfigToml(quotePath, customDir);
        Assert.Contains("command = \"C:\\\\Users\\\\O'Connor\\\\Dart\\\\dartctl.exe\"", codexTomlEscaped);
        Assert.Contains($"args = [\"mcp\", \"--data-dir\", '{Path.GetFullPath(customDir)}']", codexTomlEscaped);

        Assert.Equal(
            $"codex mcp add dart_network -- \"{sync1.TargetPath}\" mcp",
            CliEnvironmentService.BuildCodexMcpAddCommand(sync1.TargetPath));
        Assert.Equal(
            $"codex mcp add dart_network -- \"{sync1.TargetPath}\" mcp --data-dir \"{Path.GetFullPath(customDir)}\"",
            CliEnvironmentService.BuildCodexMcpAddCommand(sync1.TargetPath, customDir));
        var bmDefault = BackupManifestVerifier.ComputeExpectedForSnapshot(new BackupData
        {
            Settings = new AppSettings { ControlMode = ControlConstants.ModeReadOnly }
        });
        var bmRw = BackupManifestVerifier.ComputeExpectedForSnapshot(new BackupData
        {
            Settings = new AppSettings { ControlMode = ControlConstants.ModeReadWrite }
        });
        Assert.NotEqual(bmDefault.Settings, bmRw.Settings);

        // 4. Real compiled dartctl.exe subprocess smoke test (--version, --help, and MCP stdio NDJSON + Content-Length)
        var cliExe = CliEnvironmentService.ResolveSourceCliExePath();
        Assert.NotNull(cliExe);
        Assert.True(File.Exists(cliExe!), $"Expected built dartctl.exe at {cliExe}");

        var slnDir = new DirectoryInfo(AppContext.BaseDirectory);
        while (slnDir != null && !File.Exists(Path.Combine(slnDir.FullName, "Dart.sln"))) slnDir = slnDir.Parent;
        Assert.NotNull(slnDir);
        var deepAppDir = Path.Combine(slnDir!.FullName, "src", "Dart.App", "bin", "x64", "Release",
            "net11.0-windows10.0.19041.0", "win-x64");
        var deepCliExe = CliEnvironmentService.ResolveSourceCliExePath(deepAppDir);
        Assert.NotNull(deepCliExe);
        Assert.True(File.Exists(deepCliExe!), $"Expected built dartctl.exe from deep path, got {deepCliExe}");

        static async Task<(int Code, string Stdout)> RunCliAsync(string exe, string args, string? stdinPayload = null)
        {
            using var p = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    RedirectStandardInput = stdinPayload != null,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    CreateNoWindow = true
                }
            };
            p.Start();
            if (stdinPayload != null)
            {
                await p.StandardInput.WriteAsync(stdinPayload);
                await p.StandardInput.FlushAsync();
                p.StandardInput.Close();
            }
            var outText = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            return (p.ExitCode, outText);
        }

        var (vCode, vOut) = await RunCliAsync(cliExe!, "--version");
        Assert.Equal(0, vCode);
        Assert.StartsWith("dartctl ", vOut.Trim());

        var (hCode, hOut) = await RunCliAsync(cliExe!, "--help");
        Assert.Equal(0, hCode);
        Assert.Contains("dartctl route explain", hOut);

        const string ndjsonSession =
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\"}}\n" +
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/list\"}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"resources/list\"}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"prompts/list\"}\n";
        var (mcpCode, mcpOut) = await RunCliAsync(cliExe!, "mcp", ndjsonSession);
        Assert.Equal(0, mcpCode);
        var mcpLines = mcpOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(5, mcpLines.Length);
        Assert.Contains("\"dart-network-control\"", mcpLines[0]);
        Assert.Contains("\"id\":2", mcpLines[1]);
        Assert.Contains("\"dart_route_explain\"", mcpLines[2]);
        Assert.Contains("\"dart_get_status\"", mcpLines[2]);
        Assert.Contains("\"resources\":[]", mcpLines[3]);
        Assert.Contains("\"prompts\":[]", mcpLines[4]);

        const string clBody = "{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"ping\"}";
        var clFrame = $"Content-Length: {Encoding.UTF8.GetByteCount(clBody)}\r\n\r\n{clBody}";
        var (clCode, clOut) = await RunCliAsync(cliExe!, "mcp", clFrame);
        Assert.Equal(0, clCode);
        Assert.StartsWith("Content-Length:", clOut);
        Assert.Contains("\"id\":9", clOut);
    }

    [Fact]
    public async Task GeoDataAndReleaseUpdate_CancelledWhileCoreStopped_AbortsCleanlyWithoutFallbackOrDigestError()
    {
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "amd64";
        var zipName = $"fletch-windows-{arch}-v99.0.0.zip";

        using var rsa = RSA.Create(2048);
        var certReq = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        certReq.CertificateExtensions.Add(san.Build());
        using var ephemeralCert = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        using var serverCert = X509CertificateLoader.LoadPkcs12(ephemeralCert.Export(X509ContentType.Pfx), password: null);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var baseUrl = $"https://127.0.0.1:{port}";
        var releaseJson = $$"""
            {
              "tag_name": "v99.0.0",
              "html_url": "{{baseUrl}}/releases/tag/v99.0.0",
              "assets": [
                { "name": "{{zipName}}", "browser_download_url": "{{baseUrl}}/{{zipName}}", "size": 1024 },
                { "name": "SHA256SUMS.txt", "browser_download_url": "{{baseUrl}}/SHA256SUMS.txt", "size": 120 }
              ]
            }
            """;
        var releaseBytes = Encoding.UTF8.GetBytes(releaseJson);
        var shaStallReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var rawStream = client.GetStream())
                    await using (var ssl = new SslStream(rawStream, leaveInnerStreamOpen: true))
                    {
                        try
                        {
                            await ssl.AuthenticateAsServerAsync(serverCert, false, false).ConfigureAwait(false);
                            var buf = new byte[2048];
                            using var ms = new MemoryStream();
                            var reqText = "";
                            while (ms.Length < 16384)
                            {
                                var n = await ssl.ReadAsync(buf, serverCts.Token).ConfigureAwait(false);
                                if (n <= 0) return;
                                ms.Write(buf, 0, n);
                                reqText = Encoding.ASCII.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                                if (reqText.Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                            }
                            var firstLine = reqText.Split("\r\n", StringSplitOptions.None)[0];
                            if (firstLine.Contains("/SHA256SUMS.txt", StringComparison.Ordinal))
                            {
                                shaStallReached.TrySetResult();
                                await Task.Delay(Timeout.Infinite, serverCts.Token).ConfigureAwait(false);
                                return;
                            }
                            var hdr = Encoding.ASCII.GetBytes(
                                $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {releaseBytes.Length}\r\nConnection: close\r\n\r\n");
                            await ssl.WriteAsync(hdr, serverCts.Token).ConfigureAwait(false);
                            await ssl.WriteAsync(releaseBytes, serverCts.Token).ConfigureAwait(false);
                            await ssl.FlushAsync(serverCts.Token).ConfigureAwait(false);
                            try { await ssl.ShutdownAsync().ConfigureAwait(false); } catch { }
                            try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                            while (await rawStream.ReadAsync(buf, serverCts.Token).ConfigureAwait(false) > 0) { }
                        }
                        catch { }
                    }
                });
            }
        });

        var dir = Path.Combine(_tempDir, "geo-cancel-stopped");
        var noBin = Path.Combine(dir, "no-bin");
        Directory.CreateDirectory(noBin);
        using var ctrl = new DartController(dir, bundledBinDirectory: noBin, proxyBackend: new NoOpSystemProxyBackend());
        Assert.False(ctrl.Core.IsRunning);

        UpdateService.LoopbackTestPinnedCertSha256 = serverCert.GetCertHashString(HashAlgorithmName.SHA256);
        try
        {
            // Part 1: Cancelling while ResolveShaAsync is fetching SHA256SUMS.txt must cancel cleanly (not swallow into missing-digest)
            using var shaCts = new CancellationTokenSource();
            var checkTask = ctrl.Updates.CheckFletchCoreUpdateAsync(
                "0.11.0", proxyPort: 0, ct: shaCts.Token, overrideReleaseApiUrl: $"{baseUrl}/releases/latest");
            await shaStallReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            shaCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checkTask.WaitAsync(TimeSpan.FromSeconds(5)));

            // Part 2: Cancelling UpdateGeoDataSafelyAsync while core is stopped + SuppressThrowing dialog awaiter
            var hookEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl.Updates.UpdateGeoDataTestHook = async (_, hookCt) =>
            {
                hookEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, hookCt);
            };
            using var dialogCts = new CancellationTokenSource();
            var geoTask = ctrl.UpdateGeoDataSafelyAsync(progress: null, ct: dialogCts.Token);
            await hookEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            dialogCts.Cancel();

            var rethrowsAtAwaiter = 0;
            void OnFirstChance(object? s, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
            {
                if (e.Exception is OperationCanceledException) Interlocked.Increment(ref rethrowsAtAwaiter);
            }
            // Wait until geoTask transitions to Canceled, then verify SuppressThrowing awaiter throws 0 exceptions
            await Task.WhenAny(geoTask, Task.Delay(5000));
            Assert.True(geoTask.IsCanceled);

            AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
            try
            {
                await geoTask.ConfigureAwait(
                    ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= OnFirstChance;
            }
            Assert.Equal(0, Volatile.Read(ref rethrowsAtAwaiter));
            Assert.Equal(0, ctrl.PendingRecoveryCount);
            Assert.Contains(ctrl.Core.GetRecentLogs(),
                l => l.Line.Contains("UpdateGeoData Cancelled", StringComparison.Ordinal));

            // Part 3: ControlPipeServer Reconfigure -> StopAsync and Win32Native.TryCheckLoopbackTcpPortsListening
            ctrl.ControlServer.Reconfigure(ControlConstants.ModeReadOnly);
            await Task.Delay(30);
            await ctrl.ControlServer.StopAsync(forShutdown: true).WaitAsync(TimeSpan.FromSeconds(3));

            int unboundPort;
            using (var probeListener = new TcpListener(IPAddress.Loopback, 0))
            {
                probeListener.Start();
                unboundPort = ((IPEndPoint)probeListener.LocalEndpoint).Port;
            }
            var tableOk = Win32Native.TryCheckLoopbackTcpPortsListening(
                port, unboundPort, Environment.ProcessId, out var boundListening, out var unboundListening);
            if (tableOk)
            {
                Assert.True(boundListening);
                Assert.False(unboundListening);
            }
            else
            {
                Assert.False(boundListening);
                Assert.False(unboundListening);
            }
            Assert.True(Win32Native.TryCheckLoopbackTcpPortsListening(0, 0, 0, out var z1, out var z2) && z1 && z2);
        }
        finally
        {
            UpdateService.LoopbackTestPinnedCertSha256 = null;
            serverCts.Cancel();
            listener.Stop();
            await Task.WhenAny(serverTask, Task.Delay(1000));
        }
    }

    [Fact]
    public async Task McpAndCli_PerRpcTimeouts_ProtocolNegotiation_AndBufferedFraming()
    {
        // 1. BoundedByteStreamReader unit checks: trickle chunks, split CRLF, pipelined Content-Length+NDJSON, oversized drain
        var clPayload = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}";
        var clBytes = Encoding.UTF8.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(clPayload)}\r\nX-Test: ok\r\n\r\n{clPayload}");
        var ndjsonTail = Encoding.UTF8.GetBytes("{\"id\":2}\r\n");
        var combined = new byte[clBytes.Length + ndjsonTail.Length];
        clBytes.CopyTo(combined, 0);
        ndjsonTail.CopyTo(combined, clBytes.Length);

        using (var trickle = new ChunkedReadTestStream(combined, chunkSize: 7))
        {
            var r = new BoundedByteStreamReader(trickle, bufferSize: 64);
            var h1 = await r.ReadLineAsync(1024, default);
            Assert.False(h1.Eof || h1.TooLarge);
            Assert.Equal($"Content-Length: {Encoding.UTF8.GetByteCount(clPayload)}", Encoding.ASCII.GetString(h1.Line));
            var h2 = await r.ReadLineAsync(1024, default);
            Assert.Equal("X-Test: ok", Encoding.ASCII.GetString(h2.Line));
            var hEnd = await r.ReadLineAsync(1024, default);
            Assert.Empty(hEnd.Line);
            var body = await r.ReadExactAsync(Encoding.UTF8.GetByteCount(clPayload), default);
            Assert.NotNull(body);
            Assert.Equal(clPayload, Encoding.UTF8.GetString(body!));
            var next = await r.ReadLineAsync(1024, default);
            Assert.False(next.Eof || next.TooLarge);
            Assert.Equal("{\"id\":2}", Encoding.UTF8.GetString(next.Line));
            var eof = await r.ReadLineAsync(1024, default);
            Assert.True(eof.Eof);
        }

        // Oversized line with drainOversized: true reports TooLarge and stays synchronized for the next frame
        var oversizedData = Encoding.ASCII.GetBytes(new string('X', 200) + "\r\n{\"ok\":true}\n");
        using (var overStream = new ChunkedReadTestStream(oversizedData, chunkSize: 19))
        {
            var r = new BoundedByteStreamReader(overStream, bufferSize: 64);
            var first = await r.ReadLineAsync(64, default, drainOversized: true);
            Assert.False(first.Eof);
            Assert.True(first.TooLarge);
            var second = await r.ReadLineAsync(64, default, drainOversized: true);
            Assert.False(second.Eof || second.TooLarge);
            Assert.Equal("{\"ok\":true}", Encoding.ASCII.GetString(second.Line));
        }

        // Runaway oversized line exceeding maxBytes * 4 aborts draining with Eof=true, TooLarge=true
        var runawayData = Encoding.ASCII.GetBytes(new string('Y', 400));
        using (var runawayStream = new ChunkedReadTestStream(runawayData, chunkSize: 32))
        {
            var r = new BoundedByteStreamReader(runawayStream, bufferSize: 64);
            var res = await r.ReadLineAsync(64, default, drainOversized: true);
            Assert.True(res.Eof);
            Assert.True(res.TooLarge);
        }

        // 2. Compiled dartctl.exe: MCP protocolVersion negotiation + pipelined >4 KB Content-Length + ping
        var cliExe = CliEnvironmentService.ResolveSourceCliExePath();
        Assert.NotNull(cliExe);
        Assert.True(File.Exists(cliExe!), $"Expected built dartctl.exe at {cliExe}");

        static async Task<(int Code, string Stdout, string Stderr, long ElapsedMs)> RunCliTimedAsync(
            string exe, string args, string? stdinPayload = null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var p = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    RedirectStandardInput = stdinPayload != null,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    CreateNoWindow = true
                }
            };
            p.Start();
            if (stdinPayload != null)
            {
                await p.StandardInput.WriteAsync(stdinPayload);
                await p.StandardInput.FlushAsync();
                p.StandardInput.Close();
            }
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            return (p.ExitCode, await outTask, await errTask, sw.ElapsedMilliseconds);
        }

        const string versionSession =
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\"}}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-11-25\"}}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2099-01-01\"}}\n";
        var (verCode, verOut, _, _) = await RunCliTimedAsync(cliExe!, "mcp", versionSession);
        Assert.Equal(0, verCode);
        var verLines = verOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(4, verLines.Length);
        Assert.Contains("\"protocolVersion\":\"2024-11-05\"", verLines[0]);
        Assert.Contains("\"protocolVersion\":\"2025-06-18\"", verLines[1]);
        Assert.Contains("\"protocolVersion\":\"2025-11-25\"", verLines[2]);
        Assert.Contains("\"protocolVersion\":\"2025-11-25\"", verLines[3]);
        Assert.DoesNotContain("2099-01-01", verLines[3]);

        // Pipelined >5 KB Content-Length frame followed immediately by another Content-Length ping
        var bigArg = new string('a', 5200);
        var bigReq =
            $"{{\"jsonrpc\":\"2.0\",\"id\":10,\"method\":\"tools/call\"," +
            $"\"params\":{{\"name\":\"nonexistent_tool\",\"arguments\":{{\"pad\":\"{bigArg}\"}}}}}}";
        var pingReq = "{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":\"ping\"}";
        var pipelinedCl =
            $"Content-Length: {Encoding.UTF8.GetByteCount(bigReq)}\r\n\r\n{bigReq}" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(pingReq)}\r\n\r\n{pingReq}";
        var (pipeClCode, pipeClOut, _, _) = await RunCliTimedAsync(cliExe!, "mcp", pipelinedCl);
        Assert.Equal(0, pipeClCode);
        Assert.Contains("\"id\":10", pipeClOut);
        Assert.Contains("Unknown tool", pipeClOut);
        Assert.Contains("\"id\":11", pipeClOut);

        // 3. Per-RPC timeout (rpc_timeout) and non-blocking MCP recovery over an isolated Named Pipe
        var noServerDir = Path.Combine(_tempDir, "no-pipe-srv");
        var (nrCode, nrOut, _, _) = await RunCliTimedAsync(
            cliExe!, $"status --json --data-dir \"{noServerDir}\" --timeout-ms 250");
        Assert.Equal(1, nrCode);
        Assert.Contains("\"not_running\"", nrOut);

        if (!OperatingSystem.IsWindows()) return;
        var stallDir = Path.Combine(_tempDir, "stall-pipe-srv");
        Directory.CreateDirectory(stallDir);
        var pipeName = ControlConstants.BuildPipeName(WindowsIdentity.GetCurrent().User!.Value, stallDir);
        using var srvCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var connCount = 0;

        var pipeServerTask = Task.Run(async () =>
        {
            while (!srvCts.IsCancellationRequested)
            {
                var srv = new System.IO.Pipes.NamedPipeServerStream(
                    pipeName, System.IO.Pipes.PipeDirection.InOut, 4,
                    System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                try
                {
                    await srv.WaitForConnectionAsync(srvCts.Token);
                }
                catch
                {
                    srv.Dispose();
                    break;
                }
                var seq = Interlocked.Increment(ref connCount);
                _ = Task.Run(async () =>
                {
                    using (srv)
                    {
                        try
                        {
                            var br = new BoundedByteStreamReader(srv);
                            var (eof, _, line) = await br.ReadLineAsync(ControlConstants.MaxPipeFrameBytes, srvCts.Token);
                            if (eof) return;
                            if (seq is 1 or 2)
                            {
                                await Task.Delay(Timeout.Infinite, srvCts.Token);
                                return;
                            }
                            using var doc = JsonDocument.Parse(line);
                            var id = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                            var reply = JsonSerializer.SerializeToUtf8Bytes(new ControlRpcResponse
                            {
                                Id = id,
                                Ok = true,
                                Data = new()
                                {
                                    Status = new() { AppVersion = "3.3.0", Running = true, RuntimeState = "running" }
                                }
                            }, DartJsonContext.Compact.ControlRpcResponse);
                            var framed = new byte[reply.Length + 1];
                            reply.CopyTo(framed, 0);
                            framed[^1] = (byte)'\n';
                            await srv.WriteAsync(framed, srvCts.Token);
                            await srv.FlushAsync(srvCts.Token);
                        }
                        catch { }
                    }
                });
            }
        });

        try
        {
            // Give the listener a brief moment to bind the first instance
            await Task.Delay(50);

            // One-shot CLI hits connection #1 (stalls) -> exits quickly with rpc_timeout
            var (toCode, toOut, _, toMs) = await RunCliTimedAsync(
                cliExe!, $"status --json --data-dir \"{stallDir}\" --timeout-ms 250");
            Assert.Equal(1, toCode);
            Assert.Contains("\"rpc_timeout\"", toOut);
            Assert.True(toMs < 3000, $"Expected fast rpc_timeout (<3000ms), got {toMs}ms");

            // MCP hits connection #2 (stalls -> rpc_timeout), then ping succeeds, then connection #3 returns OK status
            const string mcpRecoverySession =
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"dart_get_status\",\"arguments\":{}}}\n" +
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}\n" +
                "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"dart_get_status\",\"arguments\":{}}}\n";
            var (recCode, recOut, _, recMs) = await RunCliTimedAsync(
                cliExe!, $"mcp --data-dir \"{stallDir}\" --timeout-ms 250", mcpRecoverySession);
            Assert.Equal(0, recCode);
            Assert.True(recMs < 5000, $"Expected non-blocking MCP recovery (<5000ms), got {recMs}ms");
            var recLines = recOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(3, recLines.Length);
            Assert.Contains("\"isError\":true", recLines[0]);
            Assert.Contains("rpc_timeout", recLines[0]);
            Assert.Contains("\"id\":2", recLines[1]);
            Assert.Contains("\"isError\":false", recLines[2]);
            Assert.Contains("3.3.0", recLines[2]);
        }
        finally
        {
            srvCts.Cancel();
            await Task.WhenAny(pipeServerTask, Task.Delay(1000));
        }
    }

    [Fact]
    public async Task AuditFixes_Commit1_RulesCliMcpMainConfigFakeIpWildcardAndDisposeQuit()
    {
        // 1. ClashYamlParser hydrates socks5 as "socks5" (not "socks")
        var parsedSocks = ClashYamlParser.Parse("""
            proxies:
              - name: LocalSocks
                type: socks5
                server: 127.0.0.1
                port: 1080
            """);
        Assert.Equal("socks5", Assert.Single(parsedSocks.Nodes).Type);

        // 2. MainConfig accepts log-level: trace and rejects tun.mtu > 9000
        var s = new AppSettings();
        CoreConfigBuilder.ValidateAndApplyMainConfigToSettings("log-level: trace\ntun:\n  mtu: 1500\n", s, true);
        Assert.Equal("trace", s.LogLevel);
        Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ValidateAndApplyMainConfigToSettings("tun:\n  mtu: 16384\n", new AppSettings(), true));

        // 3. ToolboxService Fake-IP covers 100.127.0.0/16 & fc00::/18 without falsely matching fc01::1,
        //    and offline InspectRouteAsync resolves DOMAIN-WILDCARD with exact confidence
        Assert.True(ToolboxService.IsFakeIpAddress(IPAddress.Parse("100.127.0.5")));
        Assert.True(ToolboxService.IsFakeIpAddress(IPAddress.Parse("fc00::1234")));
        Assert.False(ToolboxService.IsFakeIpAddress(IPAddress.Parse("fc01::1")));

        var tbDir = Path.Combine(_tempDir, "tb-wildcard");
        var tbStore = new AppStore(tbDir);
        var tbCore = new CoreManager(tbStore);
        using var tbApi = new ClashApiClient();
        var wcBuilt = new BuiltCoreConfig { Rules = ["DOMAIN-WILDCARD,*.corp.example,DIRECT", "MATCH,DIRECT"] };
        var tb = new ToolboxService(tbStore, tbCore, tbApi,
            () => Task.FromResult((new HydratedSubscription(), wcBuilt)));
        var wcRes = await tb.InspectRouteAsync("git.corp.example", resolveDns: false);
        Assert.Equal("DOMAIN-WILDCARD", wcRes.MatchedType);
        Assert.Equal("DIRECT", wcRes.FinalOutbound);
        Assert.Equal("exact", wcRes.Confidence);

        // 4. ControlPipeServer manage_rule supports DOMAIN, DOMAIN-KEYWORD, DST-PORT, policy-group outbound,
        //    and action=list under readonly mode; list_rules handles Mode="text"
        var ctrlDir = Path.Combine(_tempDir, "pipe-rules");
        var noBin = Path.Combine(_tempDir, "no-bin-pipe");
        Directory.CreateDirectory(noBin);
        using var ctrl = new DartController(ctrlDir, noBin);
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-grp",
            Name = "GrpSub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "HK-1", Type = "ss", Server = "1.2.3.4", Port = 443, Cipher = "aes-128-gcm", Password = "pw" }],
            PolicyGroups = [new PolicyGroup { Name = "Streaming", Type = "select", Members = ["HK-1", "DIRECT"] }]
        });
        ctrl.Store.CommitProfileActivation("sub-grp");
        ctrl.Store.UpdateSettings(x => { x.ControlMode = ControlConstants.ModeReadWrite; x.UseBuiltinRules = false; });

        var rDom = await ctrl.ControlServer.DispatchRequestAsync(new()
        {
            Id = "1", Method = "manage_rule",
            Params = new() { Action = "add", RuleType = "DOMAIN", Value = "exact.example.com", Outbound = "DIRECT" }
        }, CancellationToken.None);
        Assert.True(rDom.Ok, rDom.Error);

        var rKw = await ctrl.ControlServer.DispatchRequestAsync(new()
        {
            Id = "2", Method = "manage_rule",
            Params = new() { Action = "add", RuleType = "DOMAIN-KEYWORD", Value = "mykw", Outbound = "REJECT" }
        }, CancellationToken.None);
        Assert.True(rKw.Ok, rKw.Error);

        var rPort = await ctrl.ControlServer.DispatchRequestAsync(new()
        {
            Id = "3", Method = "manage_rule",
            Params = new() { Action = "add", RuleType = "DST-PORT", Value = "8443", Outbound = "Streaming" }
        }, CancellationToken.None);
        Assert.True(rPort.Ok, rPort.Error);

        ctrl.Store.UpdateSettings(x => x.ControlMode = ControlConstants.ModeReadOnly);
        var rList = await ctrl.ControlServer.DispatchRequestAsync(new()
        {
            Id = "4", Method = "manage_rule", Params = new() { Action = "list" }
        }, CancellationToken.None);
        Assert.True(rList.Ok, rList.Error);
        Assert.Contains(rList.Data!.Rules!.LocalRules, r => r.Type == "RAW" && r.Value.Contains("8443"));
        Assert.Contains(rList.Data!.Rules!.LocalRules, r => r.Type == "DOMAIN" && r.Value.Contains("exact.example.com"));
        Assert.Contains(rList.Data!.Rules!.LocalRules, r => r.Type == "DOMAIN-KEYWORD" && r.Value.Contains("mykw"));

        // 5. Compiled dartctl.exe rejects unknown flags & bad ints with exit 2 and parses Content-Type before Content-Length
        var cliExe = CliEnvironmentService.ResolveSourceCliExePath();
        Assert.NotNull(cliExe);
        static async Task<(int Code, string Stdout, string Stderr)> RunCliAsync(string exe, string args, string? stdin = null)
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe, args)
            {
                RedirectStandardInput = stdin != null,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = System.Diagnostics.Process.Start(psi)!;
            if (stdin != null)
            {
                await p.StandardInput.WriteAsync(stdin);
                p.StandardInput.Close();
            }
            var oTask = p.StandardOutput.ReadToEndAsync();
            var eTask = p.StandardError.ReadToEndAsync();
            using var cliCts = new CancellationTokenSource(10_000);
            try { await p.WaitForExitAsync(cliCts.Token); }
            catch (OperationCanceledException) { try { if (!p.HasExited) p.Kill(true); } catch { } throw; }
            return (p.ExitCode, await oTask, await eTask);
        }

        var badFlag = await RunCliAsync(cliExe!, "proxy off --datadir D:\\Nope");
        Assert.Equal(2, badFlag.Code);
        var badInt = await RunCliAsync(cliExe!, "node list --limit abc");
        Assert.Equal(2, badInt.Code);
        var badConn = await RunCliAsync(cliExe!, "conn bogus");
        Assert.Equal(2, badConn.Code);

        var pingJson = "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"ping\"}";
        var framed = $"Content-Type: application/vscode-jsonrpc; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(pingJson)}\r\n\r\n{pingJson}";
        var mcpOut = await RunCliAsync(cliExe!, "mcp", framed);
        Assert.Equal(0, mcpOut.Code);
        Assert.Contains("\"id\":7", mcpOut.Stdout);
        Assert.Contains("\"result\":{}", mcpOut.Stdout);

        // 6. Codex MCP add command trims trailing separator from data-dir
        var codexCmd = CliEnvironmentService.BuildCodexMcpAddCommand(@"C:\Tools\dartctl.exe", @"D:\DartData\");
        Assert.DoesNotContain("\\\"", codexCmd);

        // 7. ElevatedTunHelperClient.Dispose() sends QUIT before releasing write lock
        var pipeName = $"dart-quit-test-{Guid.NewGuid():N}";
        using var pipeCts = new CancellationTokenSource(5_000);
        using var srv = new System.IO.Pipes.NamedPipeServerStream(
            pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
        var acceptTask = srv.WaitForConnectionAsync(pipeCts.Token);
        var cliPipe = new System.IO.Pipes.NamedPipeClientStream(
            ".", pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        await cliPipe.ConnectAsync(3_000, pipeCts.Token);
        await acceptTask;
        using var sr = new StreamReader(srv, Encoding.UTF8, false, 1024, leaveOpen: true);
        var readQuitTask = sr.ReadLineAsync(pipeCts.Token);
        using (var helperClient = new ElevatedTunHelperClient())
        {
            helperClient.AttachPipeForTest(cliPipe,
                new StreamWriter(cliPipe, Encoding.UTF8, 1024, true) { AutoFlush = true });
        }
        Assert.Equal("QUIT", await readQuitTask.AsTask().WaitAsync(pipeCts.Token));
    }

    private sealed class ChunkedReadTestStream(byte[] data, int chunkSize) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, chunkSize), data.Length - _offset);
            if (n <= 0) return 0;
            Buffer.BlockCopy(data, _offset, buffer, offset, n);
            _offset += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - _offset);
            if (n <= 0) return ValueTask.FromResult(0);
            data.AsSpan(_offset, n).CopyTo(buffer.Span);
            _offset += n;
            return ValueTask.FromResult(n);
        }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class DuplexTestStream(Stream input, Stream output) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => output.Flush();
        public override Task FlushAsync(CancellationToken ct) => output.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => input.ReadAsync(buffer, ct);
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => output.WriteAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
