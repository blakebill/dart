using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Smart;
using Dart.Core.Storage;
using Xunit;

namespace Dart.Tests;

[Collection("SerialHeavyProcessAndBenchmarks")]
public sealed class FletchKernelIntegrationTests : IDisposable
{
    private const string ValidRealityPublicKey = "cHVibGlja2V5MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM";

    private readonly string _tempDir;

    public FletchKernelIntegrationTests()
    {
        _tempDir = Path.Combine(AppContext.BaseDirectory, "test-fletchkernel-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void AppSettings_AppStore_And_BackupService_NormalizeLegacySettingsAndRoundTrip()
    {
        var defaultSettings = new AppSettings();
        Assert.Equal(AppConstants.DefaultTunStack, defaultSettings.TunStack);
        Assert.Equal("smoltcp", defaultSettings.TunStack);

        var customSettings = new AppSettings { MixedPort = 17890, TunStack = "system" };
        var cloned = customSettings.Clone();
        Assert.Equal(17890, cloned.MixedPort);
        Assert.Equal("system", cloned.TunStack);

        var legacyGvisor = new AppSettings { TunStack = "gvisor" };
        Assert.True(AppStore.RepairSettings(legacyGvisor));
        Assert.Equal("smoltcp", legacyGvisor.TunStack);

        var validDefault = new AppSettings();
        Assert.False(AppStore.RepairSettings(validDefault));
        Assert.Equal("smoltcp", validDefault.TunStack);

        // Legacy config.json containing retired coreType/coreSource & gvisor stack loads cleanly
        var legacyDir = Path.Combine(_tempDir, "legacy-config");
        Directory.CreateDirectory(legacyDir);
        File.WriteAllText(Path.Combine(legacyDir, "config.json"), """
            {
              "schemaVersion": 4,
              "settings": {
                "coreType": "mihomo",
                "coreSource": "custom",
                "tunStack": "gvisor",
                "mixedPort": 17891
              }
            }
            """);
        var legacyStore = new AppStore(legacyDir);
        Assert.Equal("smoltcp", legacyStore.GetSettings().TunStack);
        Assert.Equal(17891, legacyStore.GetSettings().MixedPort);

        var store = new AppStore(_tempDir);
        store.UpdateSettings(s =>
        {
            s.MixedPort = 17895;
            s.TunStack = "system";
        });
        Assert.Equal(17895, store.GetSettings().MixedPort);
        Assert.Equal("system", store.GetSettings().TunStack);

        var history = new ProfileHistoryStore(_tempDir);
        var backups = new BackupService(store, history);
        var backupPath = Path.Combine(_tempDir, "fletch-backup.json");
        backups.ExportBackup(backupPath);

        store.UpdateSettings(s =>
        {
            s.MixedPort = 27895;
            s.TunStack = "smoltcp";
        });
        Assert.Equal(27895, store.GetSettings().MixedPort);

        var summary = backups.SelectBackupFile(backupPath);
        backups.CommitPreparedRestore(backups.PrepareRestore(summary.Token));
        Assert.Equal(17895, store.GetSettings().MixedPort);
        Assert.Equal("system", store.GetSettings().TunStack);
    }

    [Fact]
    public void ElevatedTunHelper_PermitsFletchOnly_RejectsMihomoAndArbitraryBinaries()
    {
        var rtDir = Path.Combine(_tempDir, "rt");
        var coreDir = Path.Combine(rtDir, "core");
        var fletchDir = Path.Combine(rtDir, "fletch");
        var pinnedDir = Path.Combine(_tempDir, "protected");
        Directory.CreateDirectory(coreDir);
        Directory.CreateDirectory(fletchDir);
        Directory.CreateDirectory(pinnedDir);

        var cfg = Path.Combine(coreDir, "config.yaml");
        var mihomoBin = Path.Combine(coreDir, "mihomo.exe");
        var fletchBin = Path.Combine(fletchDir, AppConstants.FletchBinaryName);
        var evilBin = Path.Combine(fletchDir, "evil.exe");
        var pinnedMihomo = Path.Combine(pinnedDir, "mihomo.exe");
        var pinnedFletch = Path.Combine(pinnedDir, AppConstants.FletchBinaryName);
        var pinnedCmd = Path.Combine(pinnedDir, "cmd.exe");

        File.WriteAllText(cfg, "mixed-port: 7890\n");
        File.WriteAllText(mihomoBin, "stub");
        File.WriteAllText(fletchBin, "stub");
        File.WriteAllText(evilBin, "stub");
        File.WriteAllText(pinnedMihomo, "pinned-mihomo");
        File.WriteAllText(pinnedFletch, "pinned-fletch");
        File.WriteAllText(pinnedCmd, "pinned-cmd");

        Assert.True(ElevatedTunHelperServer.IsPermittedCoreBinaryName(AppConstants.FletchBinaryName));
        Assert.False(ElevatedTunHelperServer.IsPermittedCoreBinaryName("mihomo.exe"));
        Assert.False(ElevatedTunHelperServer.IsPermittedCoreBinaryName("evil.exe"));
        Assert.False(ElevatedTunHelperServer.IsPermittedCoreBinaryName("cmd.exe"));

        // Standalone mode: only fletch.exe is allowed; mihomo.exe and evil.exe are rejected
        Assert.True(ElevatedTunHelperServer.ValidateStartRequest(new TunHelperStartRequest
        {
            BinPath = fletchBin,
            ConfigYamlPath = cfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, out _));

        Assert.False(ElevatedTunHelperServer.ValidateStartRequest(new TunHelperStartRequest
        {
            BinPath = mihomoBin,
            ConfigYamlPath = cfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, out _));

        Assert.False(ElevatedTunHelperServer.ValidateStartRequest(new TunHelperStartRequest
        {
            BinPath = evilBin,
            ConfigYamlPath = cfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, out _));

        // Pinned LocalSystem service mode: client BinPath is ignored; only pinned fletch.exe is permitted
        var fletchReq = new TunHelperStartRequest
        {
            BinPath = evilBin,
            ConfigYamlPath = cfg,
            CoreDataDirectory = coreDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        };
        Assert.True(ElevatedTunHelperServer.ValidateStartRequest(fletchReq, pinnedFletch, out _));
        Assert.Equal(Path.GetFullPath(pinnedFletch), ElevatedTunHelperServer.ResolveEffectiveCoreBinaryPath(fletchReq, pinnedFletch));

        // Pinned mihomo.exe and cmd.exe must be rejected
        Assert.False(ElevatedTunHelperServer.ValidateStartRequest(fletchReq, pinnedMihomo, out _));
        Assert.False(ElevatedTunHelperServer.ValidateStartRequest(fletchReq, pinnedCmd, out _));
    }

    [Fact]
    public async Task LiveFletchKernel_EndToEnd_NativeJsonLogs_SmartFailover_FletchApi_And_DialFeedback()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc),
            $"Built fletch.exe not found; expected in bin/fletch/fletch.exe");

        var store = new AppStore(_tempDir);
        using var core = new CoreManager(store, bundledBinDirectory: Path.Combine(_tempDir, "empty-bin"));
        Directory.CreateDirectory(core.FletchDirectory);
        var stagedBin = Path.Combine(core.FletchDirectory, AppConstants.FletchBinaryName);
        File.Copy(fletchSrc!, stagedBin, overwrite: true);

        Assert.Equal(stagedBin, core.ResolveBinaryPath(bypassCache: true));

        // 1. Independent Fletch version (clean semver, no fake -dart.4 suffix)
        var ver = await core.GetCoreVersionAsync();
        Assert.NotNull(ver);
        Assert.Matches(@"^\d+\.\d+\.\d+$", ver!);
        Assert.DoesNotContain("-dart", ver!, StringComparison.OrdinalIgnoreCase);

        // 2. Spin up local HTTP target (/generate_204 + /echo), local working SOCKS5 proxy, and a closed dead port
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var httpTarget = new TcpListener(IPAddress.Loopback, 0);
        httpTarget.Start();
        var httpTargetPort = ((IPEndPoint)httpTarget.LocalEndpoint).Port;
        _ = RunLocalHttpTargetAsync(httpTarget, cts.Token);

        using var liveSocks = new TcpListener(IPAddress.Loopback, 0);
        liveSocks.Start();
        var liveSocksPort = ((IPEndPoint)liveSocks.LocalEndpoint).Port;
        _ = RunMinimalSocks5ForwarderAsync(liveSocks, httpTargetPort, cts.Token);

        // Use an active listener that rejects SOCKS5 auth immediately ([0x05, 0xFF]) instead of an unbound port:
        // on Windows, connecting to an unbound loopback port takes ~2s (SYN retries), which causes Fletch Smart v2
        // 2-way hedged failover (~200ms) to win on Live-Socks and cancel Dead-Socks before it records a dial failure.
        using var deadSocks = new TcpListener(IPAddress.Loopback, 0);
        deadSocks.Start();
        var deadPort = ((IPEndPoint)deadSocks.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    using var client = await deadSocks.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                    await using var s = client.GetStream();
                    var buf = new byte[16];
                    var n = await s.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                    if (n > 0)
                        await s.WriteAsync(new byte[] { 0x05, 0xFF }, cts.Token).ConfigureAwait(false);
                }
            }
            catch { }
        }, cts.Token);
        var mixedPort = AllocateFreePort();
        var apiPort = AllocateFreePort();

        var testUrl = $"http://127.0.0.1:{httpTargetPort}/generate_204";
        var settings = store.UpdateSettings(s =>
        {
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiPort;
            s.EnableTun = false;
            s.ClashMode = "rule";
            s.SmartMode = "balanced";
            s.TestUrl = testUrl;
            s.BlockQuic = false;
        });

        var profile = new HydratedSubscription
        {
            Id = "live-fletch-test",
            Name = "Live Fletch Test",
            Nodes =
            [
                new ProxyNode { Name = "Dead-Socks", Type = "socks", Server = "127.0.0.1", Port = deadPort },
                new ProxyNode { Name = "Live-Socks", Type = "socks", Server = "127.0.0.1", Port = liveSocksPort }
            ]
        };

        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = settings,
            Selected = AppConstants.SmartGroup,
            ClashApiSecret = core.ClashApiSecret,
            KernelSmart = true,
            KernelSmartMode = true,
            HasGeoData = false
        });

        // 3. Validate config via fletch.exe --check --log-format json
        var (validOk, validOut) = await core.ValidateConfigYamlAsync(built.Yaml, cts.Token);
        Assert.True(validOk, $"fletch.exe --check failed: {validOut}");

        using var api = new ClashApiClient();
        api.Configure(apiPort, core.ClashApiSecret);

        // 4. Launch real fletch.exe with --log-format json via CoreManager.StartAsync
        await core.StartAsync(built.Yaml, mixedPort, apiPort, enableTun: false, api, cts.Token);
        try
        {
            Assert.True(core.IsRunning);

            // Verify structured NDJSON logs were parsed into clean [component] message lines
            var logs = core.GetRecentLogs();
            Assert.Contains(logs, l => l.Line.StartsWith("[inbound]", StringComparison.Ordinal) || l.Line.StartsWith("[api]", StringComparison.Ordinal));
            Assert.DoesNotContain(logs, l => l.Line.Contains("time=\"", StringComparison.Ordinal));

            // Verify native /fletch/info endpoint
            var fletchInfo = await api.GetFletchInfoAsync(cts.Token);
            Assert.NotNull(fletchInfo);
            Assert.Equal("fletch", fletchInfo!.Engine);
            Assert.Equal(ver, fletchInfo.Version);
            Assert.True(fletchInfo.Smart);
            Assert.True(fletchInfo.Mrs);
            Assert.True(fletchInfo.Fgd);
            Assert.Equal("none", fletchInfo.GeodataBackend);

            // Ensure Proxy group points to 🧠 Smart and pin Dead-Socks first so Smart MUST failover to Live-Socks
            await api.SelectProxyAsync(AppConstants.ProxyGroup, AppConstants.SmartGroup, cts.Token);
            await api.SelectProxyAsync(AppConstants.SmartGroup, "Dead-Socks", cts.Token);

            // 5. Issue HTTP request through Mixed inbound to non-LAN host so rule mode routes via 🚀 Proxy -> 🧠 Smart
            var proxyHandler = new SocketsHttpHandler
            {
                UseProxy = true,
                Proxy = new WebProxy($"http://127.0.0.1:{mixedPort}"),
                ConnectTimeout = TimeSpan.FromSeconds(5)
            };
            using var proxiedHttp = new HttpClient(proxyHandler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(10)
            };
            var body = await proxiedHttp.GetStringAsync($"http://smart-test.example:{httpTargetPort}/echo", cts.Token);
            Assert.Equal("fletch-rust-kernel-ok", body);

            // 5b. Verify tiered data-plane route log appears at info level
            var routeLogDeadline = DateTime.UtcNow.AddSeconds(2);
            List<LogEntry> routeLogs;
            do
            {
                routeLogs = core.GetRecentLogs();
                if (routeLogs.Any(l => l.Line.Contains("[TCP]", StringComparison.Ordinal) &&
                                       l.Line.Contains("smart-test.example", StringComparison.OrdinalIgnoreCase) &&
                                       l.Line.Contains("match", StringComparison.Ordinal)))
                    break;
                await Task.Delay(50, cts.Token);
            } while (DateTime.UtcNow < routeLogDeadline);

            Assert.Contains(routeLogs, l =>
                l.Line.Contains("[TCP]", StringComparison.Ordinal) &&
                l.Line.Contains("smart-test.example", StringComparison.OrdinalIgnoreCase) &&
                l.Line.Contains("match", StringComparison.Ordinal) &&
                l.Line.Contains("using", StringComparison.Ordinal));

            // 5c. Hot-switch log level to silent via PATCH /configs (zero restart) and verify data-plane logs are suppressed
            await api.PatchLogLevelAsync("silent", cts.Token);
            var silentCfg = await api.GetConfigsAsync(4000, cts.Token);
            Assert.Equal("silent", silentCfg?.LogLevel);

            core.ClearLogs();
            var silentBody = await proxiedHttp.GetStringAsync($"http://silent-test.example:{httpTargetPort}/echo", cts.Token);
            Assert.Equal("fletch-rust-kernel-ok", silentBody);
            await Task.Delay(150, cts.Token);
            Assert.DoesNotContain(core.GetRecentLogs(), l =>
                l.Line.Contains("silent-test.example", StringComparison.OrdinalIgnoreCase) ||
                l.Line.Contains("[TCP]", StringComparison.Ordinal));

            // 5d. Hot-switch to warning, then back to info, and verify route logging resumes live
            await api.PatchLogLevelAsync("warning", cts.Token);
            var warnCfg = await api.GetConfigsAsync(4000, cts.Token);
            Assert.Equal("warning", warnCfg?.LogLevel);

            await api.PatchLogLevelAsync("info", cts.Token);
            var infoCfg = await api.GetConfigsAsync(4000, cts.Token);
            Assert.Equal("info", infoCfg?.LogLevel);

            var resumedBody = await proxiedHttp.GetStringAsync($"http://resumed-info.example:{httpTargetPort}/echo", cts.Token);
            Assert.Equal("fletch-rust-kernel-ok", resumedBody);
            var resumedDeadline = DateTime.UtcNow.AddSeconds(2);
            List<LogEntry> resumedLogs;
            do
            {
                resumedLogs = core.GetRecentLogs();
                if (resumedLogs.Any(l => l.Line.Contains("[TCP]", StringComparison.Ordinal) &&
                                         l.Line.Contains("resumed-info.example", StringComparison.OrdinalIgnoreCase)))
                    break;
                await Task.Delay(50, cts.Token);
            } while (DateTime.UtcNow < resumedDeadline);

            Assert.Contains(resumedLogs, l =>
                l.Line.Contains("[TCP]", StringComparison.Ordinal) &&
                l.Line.Contains("resumed-info.example", StringComparison.OrdinalIgnoreCase));

            // 7. Verify Clash API delay test & mode switching
            var delay = await api.TestNodeDelayAsync("Live-Socks", testUrl, force: true, ct: cts.Token);
            Assert.True(delay is > 0 and < 5000, $"Expected valid latency from /proxies/Live-Socks/delay, got {delay}");

            await api.PatchModeAsync("global", cts.Token);
            var cfgState = await api.GetConfigsAsync(4000, cts.Token);
            Assert.Equal("global", cfgState?.Mode);

            // 8. Verify native /fletch/dns/records + DNS & Fake-IP flush endpoints
            var dnsSnap = await api.GetDnsRecordsAsync(cts.Token);
            Assert.True(dnsSnap.Supported);
            Assert.NotNull(dnsSnap.Records);
            Assert.True(dnsSnap.CacheCount >= 0);
            Assert.True(dnsSnap.FakeIpCount >= 0);

            Assert.True(await api.FlushDnsCacheAsync(cts.Token));
            Assert.True(await api.FlushFakeIpCacheAsync(cts.Token));
            Assert.True(await api.ClearDnsRecordsAsync(cts.Token));

            var dnsAfterClear = await api.GetDnsRecordsAsync(cts.Token);
            Assert.True(dnsAfterClear.Supported);
            Assert.Empty(dnsAfterClear.Records);

            // 9. Verify live TUN MTU hot-switching via PATCH /configs (1500 <-> 9000) without restart
            await api.PatchTunMtuAsync(9000, cts.Token);
            var info9000 = await api.GetFletchInfoAsync(cts.Token);
            Assert.Equal(9000, info9000?.TunMtu);
            await api.PatchTunMtuAsync(1500, cts.Token);
            var info1500 = await api.GetFletchInfoAsync(cts.Token);
            Assert.Equal(1500, info1500?.TunMtu);
        }
        finally
        {
            await core.StopAsync();
        }
        // Verify graceful stdin shutdown ran cleanly instead of forced TerminateProcess
        Assert.Contains(core.GetRecentLogs(), l => l.Line.Contains("Fletch stopped cleanly", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void LogLevelNormalization_And_ConfigMapping_SupportsAllSixFletchLevels()
    {
        Assert.Equal("silent", AppConstants.NormalizeLogLevel("silent"));
        Assert.Equal("silent", AppConstants.NormalizeLogLevel("off"));
        Assert.Equal("error", AppConstants.NormalizeLogLevel("error"));
        Assert.Equal("error", AppConstants.NormalizeLogLevel("fatal"));
        Assert.Equal("warn", AppConstants.NormalizeLogLevel("warning"));
        Assert.Equal("warn", AppConstants.NormalizeLogLevel("WARN"));
        Assert.Equal("info", AppConstants.NormalizeLogLevel("unknown-value"));
        Assert.Equal("debug", AppConstants.NormalizeLogLevel("debug"));
        Assert.Equal("trace", AppConstants.NormalizeLogLevel("trace"));

        var expectedMappings = new (string Setting, string Kernel)[]
        {
            ("silent", "silent"),
            ("error", "error"),
            ("warn", "warning"),
            ("info", "info"),
            ("debug", "debug"),
            ("trace", "trace")
        };

        foreach (var (settingLevel, kernelLevel) in expectedMappings)
            Assert.Equal(kernelLevel, AppConstants.ToKernelLogLevel(settingLevel));

        var store = new AppStore(_tempDir);
        var saved = store.UpdateSettings(s => s.LogLevel = "silent");
        Assert.Equal("silent", saved.LogLevel);
        Assert.Equal("silent", store.GetSettings().LogLevel);

        var profile = new HydratedSubscription
        {
            Id = "log-level-test",
            Name = "Log Level Profile",
            Nodes = [new ProxyNode { Name = "Node-A", Type = "socks", Server = "127.0.0.1", Port = 1080 }]
        };

        foreach (var (settingLevel, kernelLevel) in expectedMappings)
        {
            var yaml = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
            {
                Settings = new AppSettings { LogLevel = settingLevel, BlockQuic = false },
                HasGeoData = false
            }).Yaml;
            Assert.Contains($"log-level: {kernelLevel}", yaml);
        }
    }

    [Fact]
    public async Task FletchProtocolFilter_AllowsVlessRealityAndVision_DropsUnsupportedProtocols()
    {
        var rawRealityProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            $$$"""{"name":"VLESS-Raw-Reality","type":"vless","server":"1.1.1.1","port":443,"uuid":"11111111-1111-1111-1111-111111111111","tls":true,"servername":"www.microsoft.com","reality-opts":{"public-key":"{{{ValidRealityPublicKey}}}","short-id":"abcd"}}""")!;
        var rawVisionProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"name":"VLESS-Raw-Vision","type":"vless","server":"1.1.1.2","port":443,"uuid":"11111111-1111-1111-1111-111111111111","tls":true,"servername":"www.microsoft.com","flow":"xtls-rprx-vision"}""")!;
        var rawWgProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"name":"WG-Node","type":"wireguard","server":"2.2.2.2","port":51820,"ip":"10.0.0.2","private-key":"priv","public-key":"pub"}""")!;
        var rawSnellProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"name":"Snell-Node","type":"snell","server":"2.2.2.3","port":443,"psk":"secret","version":4}""")!;
        var rawSsrProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"name":"SSR-Node","type":"ssr","server":"2.2.2.4","port":443,"cipher":"aes-256-cfb","password":"pw","obfs":"plain","protocol":"origin"}""")!;
        var rawHy1Proxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"name":"Hy1-Node","type":"hysteria","server":"2.2.2.7","port":443,"auth-str":"plain","up":"50","down":"200"}""")!;
        var rawMieruProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"name":"Mieru-Node","type":"mieru","server":"2.2.2.5","port":443,"username":"u","password":"p"}""")!;
        var rawSshProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"name":"SSH-Node","type":"ssh","server":"2.2.2.6","port":22,"username":"root","password":"p"}""")!;

        var profile = new HydratedSubscription
        {
            Id = "fletch-filter-test",
            Name = "Mixed Protocol Profile",
            Nodes =
            [
                // Supported protocols including native VLESS Reality & XTLS Vision
                new ProxyNode { Name = "SS-GCM", Type = "ss", Server = "10.0.0.1", Port = 8388, Cipher = "aes-256-gcm", Password = "pass" },
                new ProxyNode { Name = "SS-2022", Type = "ss", Server = "10.0.0.2", Port = 8388, Cipher = "2022-blake3-aes-128-gcm", Password = "AAAAAAAAAAAAAAAAAAAAAA==" },
                new ProxyNode { Name = "Trojan-TLS", Type = "trojan", Server = "10.0.0.3", Port = 443, Password = "pw", Servername = "example.com" },
                new ProxyNode { Name = "VLESS-WS-TLS", Type = "vless", Server = "10.0.0.4", Port = 443, Uuid = "11111111-1111-1111-1111-111111111111", Tls = true, Network = "ws", Servername = "example.com" },
                new ProxyNode { Name = "VMess-AEAD", Type = "vmess", Server = "10.0.0.5", Port = 443, Uuid = "22222222-2222-2222-2222-222222222222", AlterId = 0, Cipher = "auto", Tls = true },
                new ProxyNode { Name = "AnyTLS-Node", Type = "anytls", Server = "10.0.0.6", Port = 443, Password = "pw", Servername = "example.com" },
                new ProxyNode { Name = "Hy2-Node", Type = "hysteria2", Server = "10.0.0.7", Port = 443, Password = "pw", Servername = "example.com" },
                new ProxyNode { Name = "TUIC-Node", Type = "tuic", Server = "10.0.0.8", Port = 443, Uuid = "33333333-3333-3333-3333-333333333333", Password = "pw", Servername = "example.com" },
                new ProxyNode { Name = "SOCKS5-Node", Type = "socks", Server = "10.0.0.9", Port = 1080 },
                new ProxyNode
                {
                    Name = "VLESS-Typed-Reality",
                    Type = "vless",
                    Server = "10.0.1.1",
                    Port = 443,
                    Uuid = "11111111-1111-1111-1111-111111111111",
                    Tls = true,
                    Servername = "www.microsoft.com",
                    Reality = new RealityOptions { PublicKey = ValidRealityPublicKey, ShortId = "0123" }
                },
                new ProxyNode { Name = "VLESS-Raw-Reality", Type = "vless", Server = "1.1.1.1", Port = 443, RawProxy = rawRealityProxy },
                new ProxyNode
                {
                    Name = "VLESS-Typed-Vision",
                    Type = "vless",
                    Server = "10.0.1.2",
                    Port = 443,
                    Uuid = "11111111-1111-1111-1111-111111111111",
                    Tls = true,
                    Servername = "www.microsoft.com",
                    Flow = "xtls-rprx-vision"
                },
                new ProxyNode { Name = "VLESS-Raw-Vision", Type = "vless", Server = "1.1.1.2", Port = 443, RawProxy = rawVisionProxy },

                // Unsupported on Fletch (must be dropped and counted)
                new ProxyNode { Name = "WG-Node", Type = "wireguard", Server = "2.2.2.2", Port = 51820, RawProxy = rawWgProxy },
                new ProxyNode { Name = "Snell-Node", Type = "snell", Server = "2.2.2.3", Port = 443, RawProxy = rawSnellProxy },
                new ProxyNode { Name = "SSR-Node", Type = "ssr", Server = "2.2.2.4", Port = 443, RawProxy = rawSsrProxy },
                new ProxyNode { Name = "Hy1-Node", Type = "hysteria", Server = "2.2.2.7", Port = 443, RawProxy = rawHy1Proxy },
                new ProxyNode { Name = "Mieru-Node", Type = "mieru", Server = "2.2.2.5", Port = 443, RawProxy = rawMieruProxy },
                new ProxyNode { Name = "SSH-Node", Type = "ssh", Server = "2.2.2.6", Port = 22, RawProxy = rawSshProxy },
                new ProxyNode { Name = "SS-Legacy-RC4", Type = "ss", Server = "10.0.1.9", Port = 8388, Cipher = "rc4-md5", Password = "pw" },
                new ProxyNode
                {
                    Name = "VLESS-Legacy-Flow",
                    Type = "vless",
                    Server = "10.0.1.10",
                    Port = 443,
                    Uuid = "11111111-1111-1111-1111-111111111111",
                    Tls = true,
                    Servername = "www.microsoft.com",
                    Flow = "xtls-rprx-direct"
                },
                new ProxyNode
                {
                    Name = "VLESS-Bad-Reality",
                    Type = "vless",
                    Server = "10.0.1.11",
                    Port = 443,
                    Uuid = "11111111-1111-1111-1111-111111111111",
                    Tls = true,
                    Servername = "www.microsoft.com",
                    Reality = new RealityOptions { PublicKey = "not-32-bytes", ShortId = "0123" }
                }
            ]
        };

        // 1. All 13 supported nodes (including VLESS Reality & Vision) survive; 9 unsupported nodes are dropped
        var fletchBuilt = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { BlockQuic = false },
            HasGeoData = false,
            KernelSmart = true,
            KernelSmartMode = true
        });

        Assert.Equal(13, fletchBuilt.GeneratedNodes);
        Assert.Equal(9, fletchBuilt.DroppedNodes);
        Assert.Equal(9, fletchBuilt.IncompatibleNodes);
        Assert.Contains("protocol:wireguard", fletchBuilt.IncompatibleReasons);
        Assert.Contains("protocol:snell", fletchBuilt.IncompatibleReasons);
        Assert.Contains("protocol:ssr", fletchBuilt.IncompatibleReasons);
        Assert.Contains("protocol:hysteria", fletchBuilt.IncompatibleReasons);
        Assert.Contains("protocol:mieru", fletchBuilt.IncompatibleReasons);
        Assert.Contains("protocol:ssh", fletchBuilt.IncompatibleReasons);
        Assert.Contains("ss-cipher:rc4-md5", fletchBuilt.IncompatibleReasons);
        Assert.Contains("vless-flow:xtls-rprx-direct", fletchBuilt.IncompatibleReasons);
        Assert.Contains("vless-reality-invalid", fletchBuilt.IncompatibleReasons);

        Assert.Contains("SS-2022", fletchBuilt.Yaml);
        Assert.Contains("VLESS-WS-TLS", fletchBuilt.Yaml);
        Assert.Contains("AnyTLS-Node", fletchBuilt.Yaml);
        Assert.Contains("Hy2-Node", fletchBuilt.Yaml);
        Assert.Contains("TUIC-Node", fletchBuilt.Yaml);
        Assert.Contains("VLESS-Typed-Reality", fletchBuilt.Yaml);
        Assert.Contains("VLESS-Raw-Reality", fletchBuilt.Yaml);
        Assert.Contains("VLESS-Typed-Vision", fletchBuilt.Yaml);
        Assert.Contains("VLESS-Raw-Vision", fletchBuilt.Yaml);
        Assert.DoesNotContain("WG-Node", fletchBuilt.Yaml);
        Assert.DoesNotContain("Snell-Node", fletchBuilt.Yaml);
        Assert.DoesNotContain("SSR-Node", fletchBuilt.Yaml);
        Assert.DoesNotContain("Hy1-Node", fletchBuilt.Yaml);
        Assert.DoesNotContain("Mieru-Node", fletchBuilt.Yaml);
        Assert.DoesNotContain("SSH-Node", fletchBuilt.Yaml);
        Assert.DoesNotContain("SS-Legacy-RC4", fletchBuilt.Yaml);
        Assert.DoesNotContain("VLESS-Legacy-Flow", fletchBuilt.Yaml);
        Assert.DoesNotContain("VLESS-Bad-Reality", fletchBuilt.Yaml);

        // Verify filtered YAML (with Reality + Vision) passes real fletch.exe --check
        var fletchSrc = ResolveBuiltFletchBinary();
        CoreManager? checkerCore = null;
        if (fletchSrc != null && File.Exists(fletchSrc))
        {
            var store = new AppStore(_tempDir);
            checkerCore = new CoreManager(store, bundledBinDirectory: Path.Combine(_tempDir, "empty-bin"));
            Directory.CreateDirectory(checkerCore.FletchDirectory);
            File.Copy(fletchSrc, Path.Combine(checkerCore.FletchDirectory, AppConstants.FletchBinaryName), overwrite: true);
            var (ok, checkMsg) = await checkerCore.ValidateConfigYamlAsync(fletchBuilt.Yaml);
            Assert.True(ok, $"Filtered Fletch config failed --check: {checkMsg}");
        }

        try
        {
            // 2. Profile containing ONLY VLESS Reality + Vision succeeds and validates with fletch.exe --check
            var onlyReality = new HydratedSubscription
            {
                Id = "only-reality",
                Name = "Only Reality",
                Nodes =
                [
                    new ProxyNode
                    {
                        Name = "Reality-Only",
                        Type = "vless",
                        Server = "10.0.1.1",
                        Port = 443,
                        Uuid = "11111111-1111-1111-1111-111111111111",
                        Tls = true,
                        Servername = "www.microsoft.com",
                        Flow = "xtls-rprx-vision",
                        Reality = new RealityOptions { PublicKey = ValidRealityPublicKey, ShortId = "0123" }
                    }
                ]
            };
            var realityBuilt = CoreConfigBuilder.Build(onlyReality, new CoreConfigBuildOptions
            {
                Settings = new AppSettings { Language = "en", BlockQuic = false },
                HasGeoData = false
            });
            Assert.Equal(1, realityBuilt.GeneratedNodes);
            Assert.Equal(0, realityBuilt.IncompatibleNodes);
            Assert.Contains("Reality-Only", realityBuilt.Yaml);
            Assert.Contains("reality-opts:", realityBuilt.Yaml);
            if (checkerCore != null)
            {
                var (ok, checkMsg) = await checkerCore.ValidateConfigYamlAsync(realityBuilt.Yaml);
                Assert.True(ok, $"Only-Reality Fletch config failed --check: {checkMsg}");
            }
        }
        finally
        {
            checkerCore?.Dispose();
        }

        // 3. Profile containing ONLY unsupported nodes (e.g., WireGuard) throws a clean engine-neutral message
        var onlyWireGuard = new HydratedSubscription
        {
            Id = "only-wireguard",
            Name = "Only WireGuard",
            Nodes = [new ProxyNode { Name = "WG-Only", Type = "wireguard", Server = "2.2.2.2", Port = 51820, RawProxy = rawWgProxy }]
        };
        var ex = Assert.Throws<InvalidOperationException>(() => CoreConfigBuilder.Build(onlyWireGuard, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { Language = "en" },
            HasGeoData = false
        }));
        Assert.Contains("WIREGUARD", ex.Message);
        Assert.DoesNotContain("Mihomo", ex.Message);
    }

    [Fact]
    public async Task FletchDiagnostics_ConfigCheck_And_SupportBundle()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc),
            "Built fletch.exe not found; expected in bin/fletch/fletch.exe");

        var ctrlDir = Path.Combine(_tempDir, "ctrl");
        using var ctrl = new DartController(ctrlDir);
        ctrl.Store.UpdateSettings(s =>
        {
            s.Language = "en";
            s.BlockQuic = false;
        });
        Directory.CreateDirectory(ctrl.Core.FletchDirectory);
        File.Copy(fletchSrc!, Path.Combine(ctrl.Core.FletchDirectory, AppConstants.FletchBinaryName), overwrite: true);
        ctrl.Core.InvalidateBinaryCache();

        var sub = new HydratedSubscription
        {
            Id = "fletch-diag-sub",
            Name = "Diag Profile",
            Format = "clash",
            Nodes =
            [
                new ProxyNode { Name = "OK-Socks", Type = "socks", Server = "127.0.0.1", Port = 1080 },
                new ProxyNode
                {
                    Name = "OK-Reality",
                    Type = "vless",
                    Server = "10.0.0.1",
                    Port = 443,
                    Uuid = "11111111-1111-1111-1111-111111111111",
                    Tls = true,
                    Servername = "www.microsoft.com",
                    Reality = new RealityOptions { PublicKey = ValidRealityPublicKey, ShortId = "ab" }
                },
                new ProxyNode { Name = "Skipped-WireGuard", Type = "wireguard", Server = "10.0.0.2", Port = 51820 }
            ]
        };
        ctrl.Store.SaveSubscription(sub, makeActiveIfNone: true);

        // 1. Built config keeps valid VLESS Reality, reports skipped WireGuard metadata, and passes fletch.exe --check
        var (_, built) = await ctrl.BuildCurrentConfigInternalAsync();
        var (ok, output) = await ctrl.Core.ValidateConfigYamlAsync(built.Yaml);
        Assert.True(ok, $"ValidateConfigYamlAsync failed: {output}");
        Assert.Equal(2, built.GeneratedNodes);
        Assert.Equal(1, built.DroppedNodes);
        Assert.Equal(1, built.IncompatibleNodes);
        Assert.DoesNotContain("vless-reality", built.IncompatibleReasons);
        Assert.Contains("protocol:wireguard", built.IncompatibleReasons);

        // 2. Network diagnostics report Fletch engine + geodataBackend check
        var diag = await ctrl.Toolbox.RunNetworkDiagnosticsAsync(systemProxyEnabled: false);
        var coreCheck = Assert.Single(diag.Checks, c => c.Id == "coreInstalled");
        Assert.Equal("pass", coreCheck.Status);
        Assert.Contains("Fletch", coreCheck.Detail);
        Assert.DoesNotContain("Mihomo", coreCheck.Detail);
        Assert.Contains(diag.Checks, c => c.Id == "geodataBackend");

        // 3. Support bundle records core = "Fletch" and coreType = "fletch"
        var bundlePath = Path.Combine(_tempDir, "fletch-support-bundle.json");
        await ctrl.Toolbox.ExportDiagnosticBundleAsync(bundlePath, systemProxyOn: false);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(bundlePath));
        var runtimeObj = doc.RootElement.GetProperty("runtime");
        Assert.Equal("Fletch", runtimeObj.GetProperty("core").GetString());
        Assert.Equal("fletch", runtimeObj.GetProperty("coreType").GetString());
        Assert.Equal("fletch", doc.RootElement.GetProperty("settings").GetProperty("coreType").GetString());
    }

    [Fact]
    public async Task BundledFletchFgdOnly_StagesCleanly_And_SatisfiesFletchConfigBuild()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc),
            "Built fletch.exe not found; expected in bin/fletch/fletch.exe");

        // 1. Build a synthetic 4-in-1 fletch.fgd from raw sources into slim-bin/fletch/{fletch.exe,fletch.fgd} (no .dat/.mmdb)
        var compileScratch = Path.Combine(_tempDir, "fgd-src");
        var dlcDir = Path.Combine(compileScratch, "dlc");
        var geoipDir = Path.Combine(compileScratch, "geoip");
        Directory.CreateDirectory(dlcDir);
        Directory.CreateDirectory(geoipDir);
        File.WriteAllText(Path.Combine(dlcDir, "cn"), "domain:baidu.com\n");
        File.WriteAllText(Path.Combine(dlcDir, "google"), "domain:google.com\n");
        File.WriteAllText(Path.Combine(dlcDir, "category-ads-all"), "domain:ads.example.com\n");
        var v4Csv = Path.Combine(compileScratch, "ipv4.csv");
        File.WriteAllText(v4Csv, "8.8.8.0,8.8.8.255,US\n");
        File.WriteAllText(Path.Combine(geoipDir, "cn.txt"), "223.5.5.0/24\n");
        var asnV4Csv = Path.Combine(compileScratch, "asn-ipv4.csv");
        File.WriteAllText(asnV4Csv, "1.1.1.0,1.1.1.255,13335,Cloudflare\n");

        var bundledBin = Path.Combine(_tempDir, "slim-bin");
        var bundledFletchDir = Path.Combine(bundledBin, "fletch");
        Directory.CreateDirectory(bundledFletchDir);
        var bundledFletchExe = Path.Combine(bundledFletchDir, AppConstants.FletchBinaryName);
        var bundledFgd = Path.Combine(bundledFletchDir, AppConstants.FletchGeoDataFileName);
        File.Copy(fletchSrc!, bundledFletchExe, overwrite: true);

        await RunBuildRawAsync(bundledFletchExe, dlcDir, v4Csv, geoipDir, asnV4Csv, bundledFgd, CancellationToken.None);
        Assert.True(FileUtils.IsValidFletchGeoFile(bundledFgd));

        // 2. Boot a fresh user profile with ONLY slim-bin/fletch/{fletch.exe,fletch.fgd} (no .dat/.mmdb)
        var userDataDir = Path.Combine(_tempDir, "slim-user");
        var store = new AppStore(userDataDir);
        store.UpdateSettings(s =>
        {
            s.BlockQuic = true;
            s.UseBuiltinRules = true;
        });

        using var core = new CoreManager(store, bundledBinDirectory: bundledBin);
        Assert.Equal(bundledFletchExe, core.ResolveBinaryPath());

        // Fletch sees GeoData ready from pre-bundled fletch.fgd
        Assert.True(core.EnsureAndCheckGeoData());
        Assert.True(FileUtils.IsValidFletchGeoFile(core.FletchGeoDataPath));

        // Inventory returns the unified fletch.fgd entry with compiled status & category counts
        var inv = core.GetGeoDataInventory();
        var fgdItem = Assert.Single(inv);
        Assert.Equal(AppConstants.FletchGeoDataFileName, fgdItem.Name);
        Assert.Equal("compiled", fgdItem.Status);
        Assert.Equal(3, fgdItem.GeositeCategories);
        Assert.Equal(2, fgdItem.GeoipCategories);
        Assert.True(fgdItem.HasAsn);

        // Verify DartController.BuildCurrentConfigInternalAsync keeps GEOSITE/GEOIP & BlockQuic rules when only slim bundled fletch.fgd exists
        using var ctrl = new DartController(
            customDataDir: Path.Combine(_tempDir, "slim-ctrl"),
            bundledBinDirectory: bundledBin);
        ctrl.Store.UpdateSettings(s =>
        {
            s.BlockQuic = true;
            s.UseBuiltinRules = true;
        });
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "slim-sub",
            Name = "Slim FGD Profile",
            Nodes = [new ProxyNode { Name = "Socks-1", Type = "socks", Server = "127.0.0.1", Port = AllocateFreePort() }]
        }, makeActiveIfNone: true);

        var (_, built) = await ctrl.BuildCurrentConfigInternalAsync();
        Assert.True(FileUtils.IsValidFletchGeoFile(ctrl.Core.FletchGeoDataPath));
        Assert.Contains("GEOSITE,cn,DIRECT", built.Yaml);
        Assert.Contains("GEOIP,CN,DIRECT", built.Yaml);
        Assert.Contains("DST-PORT,443", built.Yaml);
    }

    [Fact]
    public async Task FletchRawGeoDataBuild_And_LiveStagedHotReload_EndToEnd()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc),
            "Built fletch.exe not found; expected in bin/fletch/fletch.exe");

        var store = new AppStore(_tempDir);
        using var core = new CoreManager(store, bundledBinDirectory: Path.Combine(_tempDir, "empty-bin"));
        Directory.CreateDirectory(core.FletchDirectory);
        var fletchBin = Path.Combine(core.FletchDirectory, AppConstants.FletchBinaryName);
        File.Copy(fletchSrc!, fletchBin, overwrite: true);

        // 1. Prepare raw v2fly-style domain-list-community + country CSV + override CIDR files
        var rawDir = Path.Combine(_tempDir, "raw-sources");
        var dlcDir = Path.Combine(rawDir, "dlc");
        var geoipDir = Path.Combine(rawDir, "geoip");
        Directory.CreateDirectory(dlcDir);
        Directory.CreateDirectory(geoipDir);

        File.WriteAllText(Path.Combine(dlcDir, "google"), "domain:google.com\ngoogle.cn @cn\n");
        File.WriteAllText(Path.Combine(dlcDir, "cn"), "include:google @cn\ndomain:baidu.com\n");
        File.WriteAllText(Path.Combine(dlcDir, "geolocation-!cn"), "include:google @-cn\ndomain:openai.com\n");
        var v4Csv = Path.Combine(rawDir, "ipv4.csv");
        File.WriteAllText(v4Csv, "8.8.8.0,8.8.8.255,US\n1.0.0.0,1.0.0.255,AU\n");
        File.WriteAllText(Path.Combine(geoipDir, "cn.txt"), "223.5.5.0/24\n");
        var asnV4Csv = Path.Combine(rawDir, "asn-ipv4.csv");
        File.WriteAllText(asnV4Csv, "1.1.1.0,1.1.1.255,13335,Cloudflare\n8.8.8.0,8.8.8.255,15169,Google\n");

        // Before fletch.fgd exists: inventory reports missing
        Assert.Equal("missing", Assert.Single(core.GetGeoDataInventory()).Status);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await RunBuildRawAsync(fletchBin, dlcDir, v4Csv, geoipDir, asnV4Csv, core.FletchGeoDataPath, cts.Token);
        Assert.True(FileUtils.TryReadFletchGeoHeader(core.FletchGeoDataPath, out var hdrGs, out var hdrGi, out _, out var hdrHasAsn));
        Assert.Equal(3, hdrGs);
        Assert.Equal(3, hdrGi);
        Assert.True(hdrHasAsn);

        var inspect1 = await RunInspectGeoDataAsync(fletchBin, core.FletchGeoDataPath, cts.Token);
        Assert.True(inspect1.Crc32Ok);
        Assert.Equal(3, inspect1.GeositeCategories);
        Assert.Equal(3, inspect1.GeoipCategories);
        Assert.True(inspect1.HasAsn);
        Assert.Equal(2, inspect1.AsnRanges);

        // 2. Start live fletch.exe mounted on initial raw-built 4-in-1 fletch.fgd (zero ASN.mmdb on disk), then hot-reload staged fletch.fgd.stage
        var mixedPort = AllocateFreePort();
        var apiPort = AllocateFreePort();
        var settings = store.UpdateSettings(s =>
        {
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiPort;
            s.EnableTun = false;
            s.BlockQuic = false;
        });
        var profile = new HydratedSubscription
        {
            Id = "raw-reload-sub",
            Name = "Raw Reload",
            Nodes = [new ProxyNode { Name = "Socks-Local", Type = "socks", Server = "127.0.0.1", Port = AllocateFreePort() }]
        };
        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = settings,
            ClashApiSecret = core.ClashApiSecret,
            KernelSmart = true,
            KernelSmartMode = true,
            HasGeoData = true
        });

        using var api = new ClashApiClient();
        api.Configure(apiPort, core.ClashApiSecret);
        await core.StartAsync(built.Yaml, mixedPort, apiPort, enableTun: false, api, cts.Token);
        try
        {
            var info1 = await api.GetFletchInfoAsync(cts.Token);
            Assert.NotNull(info1);
            Assert.Equal("fgd-mmap", info1!.GeodataBackend);
            Assert.Equal(3, info1.FgdGeositeCategories);
            Assert.Equal(3, info1.FgdGeoipCategories);
            Assert.True(info1.FgdHasAsn);
            Assert.Equal(2, info1.FgdAsnRanges);

            // Add a 4th GeoSite category and 3rd ASN entry and build into `fletch.fgd.stage`, then invoke live /fletch/geodata/reload
            File.WriteAllText(Path.Combine(dlcDir, "github"), "domain:github.com\n");
            File.AppendAllText(asnV4Csv, "17.0.0.0,17.255.255.255,714,Apple\n");
            var stagedFgd = Path.Combine(core.CoreDataDirectory, "fletch.fgd.stage");
            await RunBuildRawAsync(fletchBin, dlcDir, v4Csv, geoipDir, asnV4Csv, stagedFgd, cts.Token);

            var reloaded = await api.ReloadFletchGeoDataAsync(cts.Token);
            Assert.True(reloaded.Crc32Ok);
            Assert.Equal(4, reloaded.GeositeCategories);
            Assert.Equal(3, reloaded.GeoipCategories);
            Assert.True(reloaded.HasAsn);
            Assert.Equal(3, reloaded.AsnRanges);
            Assert.False(File.Exists(stagedFgd));

            var info2 = await api.GetFletchInfoAsync(cts.Token);
            Assert.NotNull(info2);
            Assert.Equal("fgd-mmap", info2!.GeodataBackend);
            Assert.Equal(4, info2.FgdGeositeCategories);
            Assert.True(info2.FgdHasAsn);
            Assert.Equal(3, info2.FgdAsnRanges);
        }
        finally
        {
            await core.StopAsync();
        }
        // Verify graceful stdin shutdown ran cleanly instead of forced TerminateProcess
        Assert.Contains(core.GetRecentLogs(), l => l.Line.Contains("Fletch stopped cleanly", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task RunBuildRawAsync(string exe, string dlc, string csv, string gdir, string asnCsv, string outFgd, CancellationToken ct)
    {
        using var p = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        foreach (var a in new[] { "geodata", "build-raw", "--dlc-dir", dlc, "--country-ipv4-csv", csv, "--geoip-dir", gdir, "--asn-ipv4-csv", asnCsv, "-o", outFgd })
            p.StartInfo.ArgumentList.Add(a);
        p.Start();
        var stdout = await p.StandardOutput.ReadToEndAsync(ct);
        var stderr = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        Assert.True(p.ExitCode == 0, $"fletch geodata build-raw failed ({p.ExitCode}): {stderr} {stdout}");
    }

    private static async Task<FletchGeodataInspectResult> RunInspectGeoDataAsync(string exe, string fgdPath, CancellationToken ct)
    {
        using var p = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        foreach (var a in new[] { "geodata", "inspect", fgdPath })
            p.StartInfo.ArgumentList.Add(a);
        p.Start();
        var stdout = await p.StandardOutput.ReadToEndAsync(ct);
        var stderr = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        Assert.True(p.ExitCode == 0, $"fletch geodata inspect failed ({p.ExitCode}): {stderr} {stdout}");
        return JsonSerializer.Deserialize(stdout, DartJsonContext.Default.FletchGeodataInspectResult)
            ?? throw new InvalidDataException("fletch geodata inspect returned empty JSON output.");
    }

    private static string? ResolveBuiltFletchBinary()
    {
        var cur = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && cur != null; i++, cur = cur.Parent)
        {
            var bundled = Path.Combine(cur.FullName, "bin", "fletch", AppConstants.FletchBinaryName);
            if (File.Exists(bundled)) return bundled;
            var sibling = Path.Combine(cur.FullName, "Kernel", "fletch", "target", "release", AppConstants.FletchBinaryName);
            if (File.Exists(sibling)) return sibling;
        }
        const string fallback = @"d:\WorkFiles\Kernel\fletch\target\release\fletch.exe";
        return File.Exists(fallback) ? fallback : null;
    }

    private static int AllocateFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task RunLocalHttpTargetAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var s = client.GetStream())
                    {
                        var buf = new byte[4096];
                        var totalRead = 0;
                        using var rcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        rcts.CancelAfter(2000);
                        while (totalRead < buf.Length)
                        {
                            var n = await s.ReadAsync(buf.AsMemory(totalRead), rcts.Token).ConfigureAwait(false);
                            if (n <= 0) break;
                            totalRead += n;
                            if (buf.AsSpan(0, totalRead).IndexOf("\r\n\r\n"u8) >= 0)
                                break;
                        }
                        if (totalRead <= 0) return;
                        var req = Encoding.ASCII.GetString(buf, 0, totalRead);
                        byte[] resp = req.Contains("/generate_204", StringComparison.Ordinal)
                            ? "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray()
                            : "HTTP/1.1 200 OK\r\nContent-Length: 21\r\nConnection: close\r\n\r\nfletch-rust-kernel-ok"u8.ToArray();
                        await s.WriteAsync(resp, ct).ConfigureAwait(false);
                        await s.FlushAsync(ct).ConfigureAwait(false);
                        try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                        using var dcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        dcts.CancelAfter(150);
                        try
                        {
                            while (await s.ReadAsync(buf, dcts.Token).ConfigureAwait(false) > 0) { }
                        }
                        catch { }
                    }
                }, ct);
            }
        }
        catch { }
    }

    private static async Task RunMinimalSocks5ForwarderAsync(TcpListener listener, int targetPort, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var s = client.GetStream())
                    {
                        var hdr = new byte[2];
                        await s.ReadExactlyAsync(hdr, ct).ConfigureAwait(false);
                        var methods = new byte[hdr[1]];
                        await s.ReadExactlyAsync(methods, ct).ConfigureAwait(false);
                        await s.WriteAsync(new byte[] { 0x05, 0x00 }, ct).ConfigureAwait(false);

                        var reqHdr = new byte[4];
                        await s.ReadExactlyAsync(reqHdr, ct).ConfigureAwait(false);
                        switch (reqHdr[3])
                        {
                            case 0x01:
                                await s.ReadExactlyAsync(new byte[4], ct).ConfigureAwait(false);
                                break;
                            case 0x03:
                                var lenB = new byte[1];
                                await s.ReadExactlyAsync(lenB, ct).ConfigureAwait(false);
                                await s.ReadExactlyAsync(new byte[lenB[0]], ct).ConfigureAwait(false);
                                break;
                            case 0x04:
                                await s.ReadExactlyAsync(new byte[16], ct).ConfigureAwait(false);
                                break;
                        }
                        await s.ReadExactlyAsync(new byte[2], ct).ConfigureAwait(false);

                        using var upstream = new TcpClient();
                        await upstream.ConnectAsync(IPAddress.Loopback, targetPort, ct).ConfigureAwait(false);
                        await s.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 0 }, ct).ConfigureAwait(false);

                        await using var up = upstream.GetStream();
                        await RelayBidirectionalAsync(client, s, upstream, up, ct).ConfigureAwait(false);
                    }
                }, ct);
            }
        }
        catch { }
    }

    private static async Task RelayBidirectionalAsync(
        TcpClient client, NetworkStream s, TcpClient upstream, NetworkStream up, CancellationToken ct)
    {
        var c2u = Task.Run(async () =>
        {
            try { await s.CopyToAsync(up, ct).ConfigureAwait(false); await up.FlushAsync(ct).ConfigureAwait(false); } catch { }
            try { upstream.Client.Shutdown(SocketShutdown.Send); } catch { }
        }, ct);
        var u2c = Task.Run(async () =>
        {
            try { await up.CopyToAsync(s, ct).ConfigureAwait(false); await s.FlushAsync(ct).ConfigureAwait(false); } catch { }
            try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
        }, ct);
        await Task.WhenAll(u2c, Task.WhenAny(c2u, Task.Delay(1500, ct))).ConfigureAwait(false);
    }

    [Fact]
    public async Task IndependentFletchUpdater_DownloadsVerifiesSha256_And_HotRestartsRunningFletch()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc),
            "Built fletch.exe not found; expected in bin/fletch/fletch.exe");

        // 1. Pack real fletch.exe into a release zip + SHA256SUMS.txt served via local HTTPS mock
        //    (Using loopback TLS prevents Defender Network Inspection Service / WdNisDrv from resetting
        //     cleartext HTTP transfers of unsigned executables to disk.)
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "amd64";
        var zipName = $"fletch-windows-{arch}-v99.0.0.zip";
        var stageSrcDir = Path.Combine(_tempDir, "fletch-release-stage");
        Directory.CreateDirectory(stageSrcDir);
        File.Copy(fletchSrc!, Path.Combine(stageSrcDir, AppConstants.FletchBinaryName), overwrite: true);
        var zipPath = Path.Combine(_tempDir, zipName);
        ZipFile.CreateFromDirectory(stageSrcDir, zipPath, CompressionLevel.Fastest, includeBaseDirectory: false);
        var zipBytes = await File.ReadAllBytesAsync(zipPath);
        var zipSha256 = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

        using var rsa = RSA.Create(2048);
        var certReq = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        certReq.CertificateExtensions.Add(san.Build());
        using var ephemeralCert = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        using var serverCert = X509CertificateLoader.LoadPkcs12(ephemeralCert.Export(X509ContentType.Pfx), password: null);

        using var httpListener = new TcpListener(IPAddress.Loopback, 0);
        httpListener.Start();
        var port = ((IPEndPoint)httpListener.LocalEndpoint).Port;
        var baseUrl = $"https://127.0.0.1:{port}";

        var releaseJson = $$"""
            {
              "tag_name": "v99.0.0",
              "draft": false,
              "prerelease": false,
              "html_url": "{{baseUrl}}/releases/tag/v99.0.0",
              "assets": [
                {
                  "name": "{{zipName}}",
                  "browser_download_url": "{{baseUrl}}/{{zipName}}",
                  "size": {{zipBytes.Length}}
                },
                {
                  "name": "SHA256SUMS.txt",
                  "browser_download_url": "{{baseUrl}}/SHA256SUMS.txt",
                  "size": 120
                }
              ]
            }
            """;
        var sumsBytes = Encoding.ASCII.GetBytes($"{zipSha256}  {zipName}\n");
        var releaseBytes = Encoding.UTF8.GetBytes(releaseJson);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var serverTask = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var client = await httpListener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            try { client.NoDelay = true; } catch { }
                            await using var rawStream = client.GetStream();
                            var chunk = new byte[1024];
                            try
                            {
                                await using (var ssl = new SslStream(rawStream, leaveInnerStreamOpen: true))
                                {
                                    await ssl.AuthenticateAsServerAsync(
                                        serverCert,
                                        clientCertificateRequired: false,
                                        checkCertificateRevocation: false).ConfigureAwait(false);

                                    var headerBuf = new MemoryStream();
                                    var reqText = "";
                                    while (headerBuf.Length < 16384)
                                    {
                                        var n = await ssl.ReadAsync(chunk, cts.Token).ConfigureAwait(false);
                                        if (n <= 0) return;
                                        headerBuf.Write(chunk, 0, n);
                                        reqText = Encoding.ASCII.GetString(headerBuf.GetBuffer(), 0, (int)headerBuf.Length);
                                        if (reqText.Contains("\r\n\r\n", StringComparison.Ordinal))
                                            break;
                                    }

                                    var firstLine = reqText.Split("\r\n", StringSplitOptions.None)[0];
                                    byte[] body;
                                    string contentType;
                                    var statusLine = "HTTP/1.1 200 OK";
                                    if (firstLine.Contains("/releases/latest", StringComparison.Ordinal))
                                    {
                                        body = releaseBytes;
                                        contentType = "application/json";
                                    }
                                    else if (firstLine.Contains("/SHA256SUMS.txt", StringComparison.Ordinal))
                                    {
                                        body = sumsBytes;
                                        contentType = "text/plain";
                                    }
                                    else if (firstLine.Contains($"/{zipName}", StringComparison.Ordinal))
                                    {
                                        body = zipBytes;
                                        contentType = "application/zip";
                                    }
                                    else
                                    {
                                        statusLine = "HTTP/1.1 404 Not Found";
                                        body = "not found"u8.ToArray();
                                        contentType = "text/plain";
                                    }

                                    var hdr = Encoding.ASCII.GetBytes(
                                        $"{statusLine}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                                    await ssl.WriteAsync(hdr, cts.Token).ConfigureAwait(false);
                                    for (var offset = 0; offset < body.Length; offset += 65536)
                                    {
                                        var len = Math.Min(65536, body.Length - offset);
                                        await ssl.WriteAsync(body.AsMemory(offset, len), cts.Token).ConfigureAwait(false);
                                    }
                                    await ssl.FlushAsync(cts.Token).ConfigureAwait(false);
                                    try { await ssl.ShutdownAsync().ConfigureAwait(false); } catch { }
                                }
                            }
                            catch
                            {
                                return;
                            }

                            try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                            using var dcts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                            dcts.CancelAfter(TimeSpan.FromSeconds(30));
                            try
                            {
                                while (await rawStream.ReadAsync(chunk, dcts.Token).ConfigureAwait(false) > 0) { }
                            }
                            catch { }
                        }
                    }, cts.Token);
                }
            }
            catch { }
        }, cts.Token);

        var ctrlDir = Path.Combine(_tempDir, "ctrl-fletch-update");
        using var ctrl = new DartController(ctrlDir);
        var mixedPort = AllocateFreePort();
        var apiPort = AllocateFreePort();
        ctrl.Store.UpdateSettings(s =>
        {
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiPort;
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.BlockQuic = false;
        });

        Directory.CreateDirectory(ctrl.Core.FletchDirectory);
        File.Copy(fletchSrc!, Path.Combine(ctrl.Core.FletchDirectory, AppConstants.FletchBinaryName), overwrite: true);
        ctrl.Core.InvalidateBinaryCache();

        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "fletch-upd-sub",
            Name = "Fletch Update Test",
            Nodes = [new ProxyNode { Name = "Socks-1", Type = "socks", Server = "127.0.0.1", Port = AllocateFreePort() }]
        }, makeActiveIfNone: true);

        UpdateService.LoopbackTestPinnedCertSha256 = serverCert.GetCertHashString(HashAlgorithmName.SHA256);
        try
        {
            // 2. CheckFletchCoreUpdateAsync detects newer v99.0.0 with SHA-256 from SHA256SUMS.txt
            var checkInfo = await ctrl.Updates.CheckFletchCoreUpdateAsync("0.11.0", 0, cts.Token, overrideReleaseApiUrl: $"{baseUrl}/releases/latest");
            Assert.True(checkInfo.HasUpdate);
            Assert.Equal("99.0.0", checkInfo.LatestVersion);
            Assert.Equal(zipSha256, checkInfo.Sha256);

            // 3. Start live Fletch core, run independent update -> cleanly stops, replaces runtime\fletch\fletch.exe, writes version marker, restarts!
            await ctrl.StartCoreAsync(cts.Token);
            Assert.True(ctrl.Core.IsRunning);
            var prevPid = ctrl.Core.ProcessId;
            var updatedVer = await ctrl.UpdateFletchCoreSafelyAsync(
                progress: null,
                ct: cts.Token,
                overrideReleaseApiUrl: $"{baseUrl}/releases/latest");
            Assert.Equal("99.0.0", updatedVer);
            Assert.True(File.Exists(Path.Combine(ctrl.Core.FletchDirectory, AppConstants.FletchBinaryName)));
            Assert.Equal("99.0.0", (await File.ReadAllTextAsync(ctrl.Core.FletchVersionMarkerPath, cts.Token)).Trim());
            Assert.True(ctrl.Core.IsRunning, "Fletch core should automatically restart after independent binary update");
            Assert.NotEqual(prevPid, ctrl.Core.ProcessId);
        }
        finally
        {
            UpdateService.LoopbackTestPinnedCertSha256 = null;
            await ctrl.StopCoreAsync();
            httpListener.Stop();
            cts.Cancel();
            try { await serverTask; } catch { }
        }

        // 4. Verify CleanupStaleRuntimeFletchIfBundledNewer removes stale downloaded runtime binary if bundled manifest declares a newer version
        var staleRoot = Path.Combine(_tempDir, "stale-runtime-check");
        var fakeBundled = Path.Combine(_tempDir, "fake-bundled-bin");
        Directory.CreateDirectory(Path.Combine(fakeBundled, "fletch"));
        File.Copy(fletchSrc!, Path.Combine(fakeBundled, "fletch", AppConstants.FletchBinaryName), overwrite: true);
        await File.WriteAllTextAsync(
            Path.Combine(fakeBundled, "manifest.json"),
            """{"schemaVersion":1,"components":[{"type":"application","name":"fletch","version":"0.11.0","binaryPath":"fletch/fletch.exe"}]}""");

        var staleStore = new AppStore(staleRoot);
        var staleRuntimeFletchDir = Path.Combine(staleRoot, "runtime", "fletch");
        Directory.CreateDirectory(staleRuntimeFletchDir);
        var staleExe = Path.Combine(staleRuntimeFletchDir, AppConstants.FletchBinaryName);
        var staleMarker = Path.Combine(staleRuntimeFletchDir, "fletch-version.txt");
        File.Copy(fletchSrc!, staleExe, overwrite: true);
        await File.WriteAllTextAsync(staleMarker, "0.5.0");

        using var cleanMgr = new CoreManager(staleStore, bundledBinDirectory: fakeBundled);
        Assert.False(File.Exists(staleExe), "Stale runtime fletch.exe should be cleaned when bundled manifest is newer");
        Assert.False(File.Exists(staleMarker));
        Assert.Equal(Path.Combine(fakeBundled, "fletch", AppConstants.FletchBinaryName), cleanMgr.ResolveBinaryPath());

        // 5. Verify bundled "-local" manifest cleans older runtime binary while keeping newer runtime downloads
        await File.WriteAllTextAsync(
            Path.Combine(fakeBundled, "manifest.json"),
            """{"schemaVersion":1,"components":[{"type":"application","name":"fletch","version":"0.17.1-local","binaryPath":"fletch/fletch.exe"}]}""");
        File.Copy(fletchSrc!, staleExe, overwrite: true);
        await File.WriteAllTextAsync(staleMarker, "0.16.0");
        using var localCleanMgr = new CoreManager(staleStore, bundledBinDirectory: fakeBundled);
        Assert.False(File.Exists(staleExe), "Bundled -local manifest should clean older stale runtime fletch.exe");
        Assert.False(File.Exists(staleMarker));

        File.Copy(fletchSrc!, staleExe, overwrite: true);
        await File.WriteAllTextAsync(staleMarker, "0.18.0");
        using var newerKeepMgr = new CoreManager(staleStore, bundledBinDirectory: fakeBundled);
        Assert.True(File.Exists(staleExe), "Newer runtime fletch.exe must be preserved against older bundled -local manifest");
        Assert.Equal(staleExe, newerKeepMgr.ResolveBinaryPath());
    }

    [Fact]
    public async Task LiveFletchKernel_AirportPrivateDns_ResolvesNodeAndDirectSplitHorizonViaPrivateUpstream()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc), "Built fletch.exe not found");

        var store = new AppStore(_tempDir);
        using var core = new CoreManager(store, bundledBinDirectory: Path.Combine(_tempDir, "empty-bin-privdns"));
        Directory.CreateDirectory(core.FletchDirectory);
        File.Copy(fletchSrc!, Path.Combine(core.FletchDirectory, AppConstants.FletchBinaryName), overwrite: true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var httpTarget = new TcpListener(IPAddress.Loopback, 0); httpTarget.Start();
        var httpPort = ((IPEndPoint)httpTarget.LocalEndpoint).Port;
        _ = RunLocalHttpTargetAsync(httpTarget, cts.Token);

        using var liveSocks = new TcpListener(IPAddress.Loopback, 0); liveSocks.Start();
        var socksPort = ((IPEndPoint)liveSocks.LocalEndpoint).Port;
        _ = RunMinimalSocks5ForwarderAsync(liveSocks, httpPort, cts.Token);

        var privQueries = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var privDns = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var privDnsPort = ((IPEndPoint)privDns.Client.LocalEndPoint!).Port;
        _ = RunMockUdpDnsServerAsync(privDns, new(StringComparer.OrdinalIgnoreCase)
        {
            ["priv-node.airport.test"] = IPAddress.Loopback,
            ["cnode.airport.internal"] = IPAddress.Loopback,
            ["portal.airport.internal"] = IPAddress.Loopback,
            ["emby.airport.internal"] = IPAddress.Loopback,
            ["hosts-real.unlisted.vendor"] = IPAddress.Loopback
        }, privQueries, cts.Token);
        using var pubDns = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var pubDnsPort = ((IPEndPoint)pubDns.Client.LocalEndPoint!).Port;
        _ = RunMockUdpDnsServerAsync(pubDns, new(StringComparer.OrdinalIgnoreCase), null, cts.Token, new(StringComparer.OrdinalIgnoreCase)
        {
            ["cname-entry.public.test"] = ("cnode.airport.internal", null, true),
            ["emby-entry.public.test"] = ("emby.airport.internal", IPAddress.Parse("198.51.100.254"), false)
        });

        var (mixedPort, apiPort) = (AllocateFreePort(), AllocateFreePort());
        var parsed = Dart.Core.Parsers.SubscriptionService.ParseContent($$"""
            hosts: { 'hosts-entry.public.test': 'hosts-real.unlisted.vendor' }
            dns: { enable: true, proxy-server-nameserver: [223.5.5.5, 119.29.29.29], nameserver: ['udp://127.0.0.1:{{privDnsPort}}'], nameserver-policy: { '+.airport.internal': 'udp://127.0.0.1:{{privDnsPort}}' } }
            proxies:
              - { name: PrivNode, type: socks5, server: priv-node.airport.test, port: {{socksPort}} }
            rules: ['DOMAIN,via-cname.example,CnameNode', 'DOMAIN-SUFFIX,airport.internal,DIRECT', 'DOMAIN,emby-entry.public.test,DIRECT', 'DOMAIN,hosts-entry.public.test,DIRECT', 'MATCH,🚀 Proxy']
            """);
        var settings = store.UpdateSettings(s => { s.MixedPort = mixedPort; s.ClashApiPort = apiPort; s.EnableTun = false; s.UseProfileDns = true; s.EnableDnsOverride = false; s.DnsLocal = $"udp://127.0.0.1:{pubDnsPort}"; s.DnsRemote = $"udp://127.0.0.1:{pubDnsPort}"; s.BlockQuic = false; });
        var nodes = new List<ProxyNode>(parsed.Nodes)
        {
            new() { Name = "CnameNode", Type = "socks5", Server = "cname-entry.public.test", Port = socksPort, CustomNodeId = "cn-cname" }
        };
        var built = CoreConfigBuilder.Build(new HydratedSubscription
        {
            Id = "live-priv-dns", Name = "Live Private DNS", Format = "clash",
            Nodes = nodes, ClashRules = parsed.ClashRules, ClashHosts = parsed.ClashHosts, ClashDns = parsed.ClashDns
        }, new CoreConfigBuildOptions { Settings = settings, Selected = "PrivNode", ClashApiSecret = core.ClashApiSecret, KernelSmart = true, KernelSmartMode = true, HasGeoData = false });
        // Isolate all non-private DNS lists strictly to our mock pubDns (never race external 223.5.5.5 / 119.29.29.29 / system DNS in CI)
        var yamlForLive = built.Yaml
            .Replace("  default-nameserver:\n    - '223.5.5.5'\n    - '119.29.29.29'\n", $"  default-nameserver:\n    - '127.0.0.1:{pubDnsPort}'\n", StringComparison.Ordinal)
            .Replace("    - '223.5.5.5'\n    - '119.29.29.29'\n    - system\n", $"    - 'udp://127.0.0.1:{pubDnsPort}'\n", StringComparison.Ordinal)
            .Replace("    - '223.5.5.5#DIRECT'\n    - '119.29.29.29#DIRECT'\n    - system\n", $"    - 'udp://127.0.0.1:{pubDnsPort}#DIRECT'\n", StringComparison.Ordinal)
            .Replace("    - '223.5.5.5'\n    - '119.29.29.29'\n", "", StringComparison.Ordinal);
        Assert.Contains($"  direct-nameserver:\n    - 'udp://127.0.0.1:{pubDnsPort}'\n", yamlForLive.Replace("\r\n", "\n"));
        Assert.DoesNotContain("223.5.5.5", yamlForLive);
        Assert.DoesNotContain("119.29.29.29", yamlForLive);
        Assert.DoesNotContain("- system", yamlForLive);

        var (validOk, validOut) = await core.ValidateConfigYamlAsync(yamlForLive, cts.Token);
        Assert.True(validOk, $"fletch.exe --check failed:\n{validOut}");

        using var api = new ClashApiClient();
        api.Configure(apiPort, core.ClashApiSecret);
        await core.StartAsync(yamlForLive, mixedPort, apiPort, enableTun: false, api, cts.Token);
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = true, Proxy = new WebProxy($"http://127.0.0.1:{mixedPort}"), ConnectTimeout = TimeSpan.FromSeconds(5) }, true) { Timeout = TimeSpan.FromSeconds(10) };
            Assert.Equal("fletch-rust-kernel-ok", await http.GetStringAsync($"http://overseas.example:{httpPort}/echo", cts.Token));
            Assert.Equal("fletch-rust-kernel-ok", await http.GetStringAsync($"http://via-cname.example:{httpPort}/echo", cts.Token));
            Assert.Equal("fletch-rust-kernel-ok", await http.GetStringAsync($"http://portal.airport.internal:{httpPort}/echo", cts.Token));
            Assert.Equal("fletch-rust-kernel-ok", await http.GetStringAsync($"http://emby-entry.public.test:{httpPort}/echo", cts.Token));
            Assert.Equal("fletch-rust-kernel-ok", await http.GetStringAsync($"http://hosts-entry.public.test:{httpPort}/echo", cts.Token));

            var snap = await api.GetDnsRecordsAsync(cts.Token);
            foreach (var q in new[] { "priv-node.airport.test", "cnode.airport.internal", "portal.airport.internal", "emby.airport.internal", "hosts-real.unlisted.vendor" })
                Assert.Contains(privQueries, seen => seen.Equals(q, StringComparison.OrdinalIgnoreCase));
            foreach (var (domain, src) in new[] { ("priv-node.airport.test", "proxy-policy"), ("cname-entry.public.test", "proxy-policy"), ("portal.airport.internal", "policy"), ("emby-entry.public.test", "policy"), ("hosts-entry.public.test", "policy") })
                Assert.Contains(snap!.Records, r => r.Domain.Equals(domain, StringComparison.OrdinalIgnoreCase) &&
                    r.Source.Equals(src, StringComparison.OrdinalIgnoreCase) && r.Upstream.Contains($":{privDnsPort}", StringComparison.Ordinal));
        }
        finally { await core.StopAsync(); cts.Cancel(); }
    }

    [Fact]
    public async Task ChainedProxy_YamlShareLinks_DagIsolation_And_PrivacyNoDirectLeak()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc), "Built fletch.exe not found");

        // 1. Clash YAML dialer-proxy + type: relay + include-all + 3-hop chain + broken relay pruning
        var yamlInput = """
            proxies:
              - { name: HK-Transit, type: socks5, server: 198.51.100.10, port: 10801 }
              - { name: US-Hop2, type: socks5, server: 198.51.100.20, port: 10802, dialer-proxy: HK-Transit }
              - { name: DE-Hop3, type: socks5, server: 198.51.100.30, port: 10803, dialer-proxy: US-Hop2 }
              - { name: UK-ViaGroup, type: socks5, server: 198.51.100.40, port: 10804, dialer-proxy: HK-Group }
              - { name: Broken-Missing, type: socks5, server: 203.0.113.99, port: 19999, dialer-proxy: NonExistentHop }
              - { name: Cyc-A, type: socks5, server: 203.0.113.101, port: 19991, dialer-proxy: Cyc-B }
              - { name: Cyc-B, type: socks5, server: 203.0.113.102, port: 19992, dialer-proxy: Cyc-A }
            proxy-groups:
              - name: HK-Group
                type: select
                proxies: [HK-Transit]
              - name: All-Include
                type: url-test
                include-all: true
              - name: Valid-Relay
                type: relay
                proxies: [HK-Transit, US-Hop2]
              - name: Broken-Relay
                type: relay
                proxies: [Missing-Transit, HK-Transit]
            rules:
              - DOMAIN,example.com,DE-Hop3
              - MATCH,🚀 Proxy
            """;
        var parsed = Dart.Core.Parsers.SubscriptionService.ParseContent(yamlInput);
        Assert.Equal("HK-Transit", parsed.Nodes.First(n => n.Name == "US-Hop2").DialerProxy);
        Assert.Equal("US-Hop2", parsed.Nodes.First(n => n.Name == "DE-Hop3").DialerProxy);

        // 2. ShareLinkParser dialer-proxy query + AppStore self-reference guard + batch dialer assignment
        Assert.True(Dart.Core.Parsers.ShareLinkParser.TryParseSingleLink(
            "socks5://u:p@198.51.100.50:1080?dialer-proxy=HK-Transit#Res-Link", out var linkNode, out _));
        Assert.NotNull(linkNode);
        Assert.Equal("HK-Transit", linkNode!.DialerProxy);
        Assert.Throws<ArgumentException>(() => AppStore.ValidateAndNormalizeCustomNode(new CustomNodeRecord
        {
            Node = new ProxyNode { Name = "SelfLoop", Type = "socks5", Server = "198.51.100.51", Port = 1080, DialerProxy = "SelfLoop" }
        }));

        using var ctrl = new DartController(customDataDir: Path.Combine(_tempDir, "chain-ctrl"),
            bundledBinDirectory: Path.Combine(_tempDir, "empty-bin-chain"));
        var batch = await ctrl.ImportCustomNodesAsync("198.51.100.60:1080:u:p#Batch-Res", "socks5", AppConstants.SmartGroup);
        Assert.Single(batch);
        Assert.Equal(AppConstants.SmartGroup, batch[0].Node.DialerProxy);

        // 3. Build Fletch YAML & validate with real fletch.exe --check
        var store = new AppStore(Path.Combine(_tempDir, "chain-dag"));
        using var core = new CoreManager(store, bundledBinDirectory: Path.Combine(_tempDir, "empty-bin-dag"));
        Directory.CreateDirectory(core.FletchDirectory);
        File.Copy(fletchSrc!, Path.Combine(core.FletchDirectory, AppConstants.FletchBinaryName), overwrite: true);

        var settings = store.UpdateSettings(s => { s.UseBuiltinRules = false; s.EnableTun = false; s.BlockQuic = false; });
        var sub = new HydratedSubscription
        {
            Id = "chain-dag-sub", Name = "Chain DAG", Format = "clash",
            Nodes = parsed.Nodes, PolicyGroups = parsed.PolicyGroups, ClashRules = parsed.ClashRules
        };
        var built = CoreConfigBuilder.Build(sub, new CoreConfigBuildOptions
        {
            Settings = settings, Selected = "DE-Hop3", ClashApiSecret = core.ClashApiSecret,
            KernelSmart = true, KernelSmartMode = true, HasGeoData = false
        });
        // Privacy no-leak assertions: broken/cyclic landing servers must NEVER appear in emitted YAML
        Assert.Equal(4, built.GeneratedNodes); // HK-Transit, US-Hop2, DE-Hop3, UK-ViaGroup
        Assert.Contains("dialer-proxy-invalid", built.IncompatibleReasons);
        Assert.DoesNotContain("203.0.113.99", built.Yaml);
        Assert.DoesNotContain("203.0.113.101", built.Yaml);
        Assert.DoesNotContain("203.0.113.102", built.Yaml);
        Assert.DoesNotContain("Broken-Relay", built.Yaml);
        Assert.DoesNotContain("dialer-proxy:", built.Yaml);
        // 3-hop flattened relay & include-all isolation (no raw include-all pulling __dart_dial__)
        Assert.Contains("name: DE-Hop3\n    type: relay\n    proxies:\n      - HK-Transit\n      - __dart_dial__US-Hop2\n      - __dart_dial__DE-Hop3",
            built.Yaml.Replace("\r\n", "\n"));
        Assert.DoesNotContain("include-all: true", built.Yaml);
        Assert.Contains("name: Valid-Relay\n    type: relay", built.Yaml.Replace("\r\n", "\n"));

        var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml, CancellationToken.None);
        Assert.True(ok, $"fletch.exe --check failed on chained DAG:\n{output}\n\nYAML:\n{built.Yaml}");
    }

    [Fact]
    public async Task LiveFletchKernel_ChainedProxy_EndToEnd_ForwardsTwoHopTrafficThroughTransitAndLandingSocks5()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc), "Built fletch.exe not found");

        var store = new AppStore(Path.Combine(_tempDir, "chain-e2e"));
        using var core = new CoreManager(store, bundledBinDirectory: Path.Combine(_tempDir, "empty-bin-chaine2e"));
        Directory.CreateDirectory(core.FletchDirectory);
        File.Copy(fletchSrc!, Path.Combine(core.FletchDirectory, AppConstants.FletchBinaryName), overwrite: true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var httpTarget = new TcpListener(IPAddress.Loopback, 0); httpTarget.Start();
        var httpPort = ((IPEndPoint)httpTarget.LocalEndpoint).Port;
        _ = RunLocalHttpTargetAsync(httpTarget, cts.Token);

        var hop1Ports = new System.Collections.Concurrent.ConcurrentBag<int>();
        var hop2Ports = new System.Collections.Concurrent.ConcurrentBag<int>();
        using var hop2Listener = new TcpListener(IPAddress.Loopback, 0); hop2Listener.Start();
        var hop2Port = ((IPEndPoint)hop2Listener.LocalEndpoint).Port;
        _ = RunInspectingSocks5ForwarderAsync(hop2Listener, p => hop2Ports.Add(p), cts.Token);

        using var hop1Listener = new TcpListener(IPAddress.Loopback, 0); hop1Listener.Start();
        var hop1Port = ((IPEndPoint)hop1Listener.LocalEndpoint).Port;
        _ = RunInspectingSocks5ForwarderAsync(hop1Listener, p => hop1Ports.Add(p), cts.Token);

        var (mixedPort, apiPort) = (AllocateFreePort(), AllocateFreePort());
        var settings = store.UpdateSettings(s =>
        {
            s.MixedPort = mixedPort; s.ClashApiPort = apiPort; s.EnableTun = false;
            s.UseBuiltinRules = true; s.BlockQuic = false; s.TestUrl = $"http://probe.example:{httpPort}/generate_204";
        });
        var sub = new HydratedSubscription
        {
            Id = "chain-e2e-sub", Name = "Chain E2E", Format = "custom",
            Nodes =
            [
                new ProxyNode { Name = "HK-Transit", Type = "socks5", Server = "127.0.0.1", Port = hop1Port },
                new ProxyNode { Name = "US-Residential", Type = "socks5", Server = "127.0.0.1", Port = hop2Port,
                    DialerProxy = AppConstants.SmartGroup },
                new ProxyNode { Name = "US-DirectChain", Type = "socks5", Server = "127.0.0.1", Port = hop2Port,
                    DialerProxy = "HK-Transit" }
            ]
        };
        var built = CoreConfigBuilder.Build(sub, new CoreConfigBuildOptions
        {
            Settings = settings, Selected = "US-Residential", ClashApiSecret = core.ClashApiSecret,
            KernelSmart = true, KernelSmartMode = true, HasGeoData = false,
            ExtraRules = ["DOMAIN,chained-e2e.example,🚀 节点选择"]
        });
        var (ok, outMsg) = await core.ValidateConfigYamlAsync(built.Yaml, cts.Token);
        Assert.True(ok, $"fletch.exe --check failed:\n{outMsg}");

        using var api = new ClashApiClient();
        api.Configure(apiPort, core.ClashApiSecret);
        await core.StartAsync(built.Yaml, mixedPort, apiPort, enableTun: false, api, cts.Token);
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = true, Proxy = new WebProxy($"http://127.0.0.1:{mixedPort}"),
                ConnectTimeout = TimeSpan.FromSeconds(5)
            }, true)
            { Timeout = TimeSpan.FromSeconds(10) };

            // 1. Two-hop traffic via SmartGroup -> HK-Transit (Hop1) -> US-Residential (Hop2) -> Target
            var body1 = await http.GetStringAsync($"http://chained-e2e.example:{httpPort}/echo", cts.Token);
            Assert.Equal("fletch-rust-kernel-ok", body1);
            Assert.Contains(hop2Port, hop1Ports);
            Assert.Contains(httpPort, hop2Ports);
            var h1Count = hop1Ports.Count; var h2Count = hop2Ports.Count;

            // 2. Switch to explicit node-to-node chain: HK-Transit (Hop1) -> US-DirectChain (Hop2) -> Target
            await api.SelectProxyAsync(AppConstants.ProxyGroup, "US-DirectChain", cts.Token);
            var body2 = await http.GetStringAsync($"http://chained-e2e.example:{httpPort}/echo", cts.Token);
            Assert.Equal("fletch-rust-kernel-ok", body2);
            Assert.True(hop1Ports.Count > h1Count, "Second chained request did not traverse Hop1.");
            Assert.True(hop2Ports.Count > h2Count, "Second chained request did not traverse Hop2.");

            // 3. End-to-end delay probe on chained node succeeds through both hops
            var delay = await api.TestNodeDelayAsync("US-DirectChain", $"http://chained-e2e.example:{httpPort}/generate_204",
                5000, force: true, ct: cts.Token);
            Assert.True(delay is > 0, $"Expected positive chained delay, got {delay}");
        }
        finally { await core.StopAsync(); cts.Cancel(); }
    }

    [Fact]
    public void Win32IpForwardTable2_StructAbiAndNonTunLpmLookup_ReadsSystemRoutesCleanly()
    {
        Assert.Equal(104, Marshal.SizeOf<Dart.Core.SystemIntegration.Win32Native.MIB_IPFORWARD_ROW2>());
        var routeCount = Dart.Core.SystemIntegration.TunAdapterService.ReadSystemIpv4RouteCountForTest();
        Assert.True(routeCount > 0, $"Expected at least one IPv4 route in Windows routing table, got {routeCount}.");

        static Dart.Core.SystemIntegration.Win32Native.MIB_IPFORWARD_ROW2 MakeV4Row(
            uint ifIdx, string ipStr, byte pfx, uint metric, byte loopback = 0) =>
            Dart.Core.SystemIntegration.TunAdapterService.MakeSyntheticIpv4RouteForTest(
                ifIdx, IPAddress.Parse(ipStr), pfx, metric, loopback);

        Dart.Core.SystemIntegration.Win32Native.MIB_IPFORWARD_ROW2[] synth =
        [
            MakeV4Row(99, "0.0.0.0", 1, 0),          // Dart TUN /1 route (must be ignored!)
            MakeV4Row(99, "128.0.0.0", 1, 0),        // Dart TUN /1 route (must be ignored!)
            MakeV4Row(12, "0.0.0.0", 0, 25),         // Physical default gateway
            MakeV4Row(15, "100.64.0.0", 10, 5),      // Tailscale adapter route
            MakeV4Row(1, "127.0.0.0", 8, 0, 1)       // Loopback (ignored)
        ];
        var tunSet = new HashSet<uint> { 99 };

        Assert.True(Dart.Core.SystemIntegration.TunAdapterService.TrySelectBestNonTunRoute(
            synth, tunSet, IPAddress.Parse("203.0.113.0"), 24, out var pubParent));
        Assert.Equal(12u, pubParent.InterfaceIndex);

        Assert.True(Dart.Core.SystemIntegration.TunAdapterService.TrySelectBestNonTunRoute(
            synth, tunSet, IPAddress.Parse("100.100.10.5"), 32, out var tsParent));
        Assert.Equal(15u, tsParent.InterfaceIndex);
    }

    [Fact]
    public async Task TunSettingsAndBypass_ConfigGeneration_Validation_And_FletchCheck()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc), "Built fletch.exe not found");

        // 1. MTU presets & normalization
        Assert.Equal(1280, AppConstants.NormalizeTunMtu(1280));
        Assert.Equal(1400, AppConstants.NormalizeTunMtu(1400));
        Assert.Equal(1492, AppConstants.NormalizeTunMtu(1492));
        Assert.Equal(1500, AppConstants.NormalizeTunMtu(0));
        Assert.Equal(1500, AppConstants.NormalizeTunMtu(1279));
        Assert.Equal(1500, AppConstants.NormalizeTunMtu(9001));
        Assert.Equal(9000, AppConstants.NormalizeTunMtu(9000));

        // 2. CIDR host-bit masking, single IP promotion, and /0 /1 safety rejection
        Assert.True(ModelNormalizers.TryNormalizeTunBypassCidr("192.168.1.5/24", out var c1));
        Assert.Equal("192.168.1.0/24", c1);
        Assert.True(ModelNormalizers.TryNormalizeTunBypassCidr("203.0.113.8", out var c2));
        Assert.Equal("203.0.113.8/32", c2);
        Assert.True(ModelNormalizers.TryNormalizeTunBypassCidr("2001:db8::1", out var c3));
        Assert.Equal("2001:db8::1/128", c3);
        Assert.False(ModelNormalizers.TryNormalizeTunBypassCidr("0.0.0.0/0", out _));
        Assert.False(ModelNormalizers.TryNormalizeTunBypassCidr("0.0.0.0/1", out _));
        Assert.False(ModelNormalizers.TryNormalizeTunBypassCidr("128.0.0.0/1", out _));
        Assert.False(ModelNormalizers.TryNormalizeTunBypassCidr("not-an-ip", out _));

        // 3. Build Fake-IP TUN config with full bypasses + validate with real fletch.exe --check
        var store = new AppStore(Path.Combine(_tempDir, "tun-bypass"));
        using var core = new CoreManager(store, bundledBinDirectory: Path.Combine(_tempDir, "empty-bin-tunbypass"));
        Directory.CreateDirectory(core.FletchDirectory);
        File.Copy(fletchSrc!, Path.Combine(core.FletchDirectory, AppConstants.FletchBinaryName), overwrite: true);

        var sub = new HydratedSubscription
        {
            Id = "tun-bypass-sub", Name = "TUN Bypass", Format = "custom",
            Nodes = [new ProxyNode { Name = "HK-1", Type = "socks5", Server = "198.51.100.10", Port = 1080 }]
        };
        var sFake = store.UpdateSettings(s =>
        {
            s.EnableTun = true; s.TunMtu = 1400; s.TunAutoRoute = true; s.TunStrictRoute = false;
            s.TunAutoDetectInterface = true; s.TunDnsHijack = true; s.TunDnsMode = "fake-ip"; s.TunBypassLan = true;
            s.TunBypassCidrs = ["203.0.113.5/24", "198.51.100.99", "0.0.0.0/1"];
            s.TunBypassProcesses = ["WeChat.exe", @"C:\Games\Game.exe"];
            s.TunBypassDomains = ["https://nas.corp.local/path", "*.stun.*.*"];
            s.BlockQuic = false; s.UseBuiltinRules = true;
        });
        Assert.Equal(["203.0.113.0/24", "198.51.100.99/32"], sFake.TunBypassCidrs);

        var builtFake = CoreConfigBuilder.Build(sub, new CoreConfigBuildOptions
        {
            Settings = sFake, Selected = "HK-1", ClashApiSecret = core.ClashApiSecret,
            KernelSmart = true, KernelSmartMode = true, HasGeoData = false
        });
        Assert.Contains("mtu: 1400", builtFake.Yaml);
        Assert.Contains("auto-route: true", builtFake.Yaml);
        Assert.Contains("strict-route: false", builtFake.Yaml);
        Assert.Contains("enhanced-mode: fake-ip", builtFake.Yaml);
        Assert.Contains("find-process-mode: strict", builtFake.Yaml);
        Assert.Contains("IP-CIDR,100.64.0.0/10,DIRECT,no-resolve", builtFake.Yaml);
        Assert.Contains("IP-CIDR,203.0.113.0/24,DIRECT,no-resolve", builtFake.Yaml);
        Assert.Contains("PROCESS-NAME,WeChat.exe,DIRECT", builtFake.Yaml);
        Assert.Contains("PROCESS-PATH,C:\\Games\\Game.exe,DIRECT", builtFake.Yaml);
        Assert.Contains("DOMAIN-SUFFIX,nas.corp.local,DIRECT", builtFake.Yaml);
        Assert.Contains("DOMAIN-WILDCARD,*.stun.*.*,DIRECT", builtFake.Yaml);
        Assert.Contains("'+.nas.corp.local'", builtFake.Yaml);
        Assert.Contains("'203.0.113.0/24'", builtFake.Yaml);

        var (ok1, out1) = await core.ValidateConfigYamlAsync(builtFake.Yaml, CancellationToken.None);
        Assert.True(ok1, $"fletch.exe --check failed on Fake-IP TUN bypass config:\n{out1}");

        // 4. Build Redir-Host TUN config with auto-route/dns-hijack/auto-detect/bypass-lan OFF + validate with fletch.exe --check
        var sRedir = sFake.Clone();
        sRedir.TunAutoRoute = false; sRedir.TunDnsHijack = false; sRedir.TunAutoDetectInterface = false;
        sRedir.TunDnsMode = "redir-host"; sRedir.TunBypassLan = false;
        sRedir.TunBypassCidrs = []; sRedir.TunBypassProcesses = []; sRedir.TunBypassDomains = [];
        var builtRedir = CoreConfigBuilder.Build(sub, new CoreConfigBuildOptions
        {
            Settings = sRedir, Selected = "HK-1", ClashApiSecret = core.ClashApiSecret,
            KernelSmart = true, KernelSmartMode = true, HasGeoData = false
        });
        Assert.Contains("auto-route: false", builtRedir.Yaml);
        Assert.Contains("auto-detect-interface: false", builtRedir.Yaml);
        Assert.Contains("dns-hijack: []", builtRedir.Yaml);
        Assert.Contains("enhanced-mode: redir-host", builtRedir.Yaml);
        Assert.DoesNotContain("IP-CIDR,10.0.0.0/8,DIRECT,no-resolve", builtRedir.Yaml);
        Assert.Contains("IP-CIDR,127.0.0.0/8,DIRECT,no-resolve", builtRedir.Yaml);

        var (ok2, out2) = await core.ValidateConfigYamlAsync(builtRedir.Yaml, CancellationToken.None);
        Assert.True(ok2, $"fletch.exe --check failed on Redir-Host TUN config:\n{out2}");
    }

    [Fact]
    public async Task HaloProtocol_RealFletchCheck_ValidatesAllModesAndRelayChain()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc), "Built fletch.exe not found");
        var store = new AppStore(Path.Combine(_tempDir, "halo-fletch"));
        using var core = new CoreManager(store, bundledBinDirectory: Path.Combine(_tempDir, "empty-bin-halo"));
        Directory.CreateDirectory(core.FletchDirectory);
        File.Copy(fletchSrc!, Path.Combine(core.FletchDirectory, AppConstants.FletchBinaryName), overwrite: true);

        var key = CoreConfigBuilder.GenerateHaloKey();
        var sub = new HydratedSubscription
        {
            Id = "halo-fletch-sub", Name = "HALO Fletch Check", Format = "custom",
            Nodes = [
                new ProxyNode { Name = "HALO-Auto", Type = "halo", Server = "edge.example.com", Port = 443, Password = key, Network = "auto", Flow = "auto", UdpRelayMode = "auto", Udp = true, PortHopInterval = 45 },
                new ProxyNode { Name = "HALO-Splice-Obfs", Type = "halo", Server = "splice.example.com", Port = 443, Password = key, Network = "quic", Flow = "halo-splice", UdpRelayMode = "quic", PortHopInterval = 0, Obfs = "salamander", ObfsPassword = "obfs-secret-password" },
                new ProxyNode { Name = "HALO-CDN-Landing", Type = "halo", Server = "cdn.example.com", Port = 443, Password = key, Servername = "cdn.example.com", Network = "h2", Flow = "halo-cdn", UdpRelayMode = "stream", H2Opts = new H2Options { Path = "/custom/halo", Host = ["cdn.example.com"] }, DialerProxy = "HALO-Auto" }
            ]
        };
        var built = CoreConfigBuilder.Build(sub, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { BlockQuic = false, UseBuiltinRules = true }, Selected = "HALO-Auto",
            ClashApiSecret = core.ClashApiSecret, KernelSmart = true, KernelSmartMode = true, HasGeoData = false
        });
        Assert.Equal((3, 0), (built.GeneratedNodes, built.IncompatibleNodes));
        Assert.Contains($"password: \"{key}\"", built.Yaml);
        Assert.Contains("udp-relay-mode: auto", built.Yaml);
        Assert.Contains("udp-relay-mode: quic", built.Yaml);
        Assert.Contains("udp-relay-mode: stream", built.Yaml);
        var (ok, output) = await core.ValidateConfigYamlAsync(built.Yaml, CancellationToken.None);
        Assert.True(ok, $"fletch.exe --check failed for HALO config:\n{output}");
    }

    private static async Task RunInspectingSocks5ForwarderAsync(TcpListener listener, Action<int> onConnectPort, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var s = client.GetStream())
                    {
                        var hdr = new byte[2]; await s.ReadExactlyAsync(hdr, ct).ConfigureAwait(false);
                        await s.ReadExactlyAsync(new byte[hdr[1]], ct).ConfigureAwait(false);
                        await s.WriteAsync(new byte[] { 0x05, 0x00 }, ct).ConfigureAwait(false);
                        var reqHdr = new byte[4]; await s.ReadExactlyAsync(reqHdr, ct).ConfigureAwait(false);
                        switch (reqHdr[3])
                        {
                            case 0x01: await s.ReadExactlyAsync(new byte[4], ct).ConfigureAwait(false); break;
                            case 0x03:
                                var lenB = new byte[1]; await s.ReadExactlyAsync(lenB, ct).ConfigureAwait(false);
                                await s.ReadExactlyAsync(new byte[lenB[0]], ct).ConfigureAwait(false); break;
                            case 0x04: await s.ReadExactlyAsync(new byte[16], ct).ConfigureAwait(false); break;
                        }
                        var pBuf = new byte[2]; await s.ReadExactlyAsync(pBuf, ct).ConfigureAwait(false);
                        var dstPort = (pBuf[0] << 8) | pBuf[1];
                        onConnectPort(dstPort);
                        using var upstream = new TcpClient();
                        await upstream.ConnectAsync(IPAddress.Loopback, dstPort, ct).ConfigureAwait(false);
                        await s.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 0 }, ct).ConfigureAwait(false);
                        await using var up = upstream.GetStream();
                        await RelayBidirectionalAsync(client, s, upstream, up, ct).ConfigureAwait(false);
                    }
                }, ct);
            }
        }
        catch { }
    }

    private static async Task RunMockUdpDnsServerAsync(
        UdpClient udp, Dictionary<string, IPAddress> records, System.Collections.Concurrent.ConcurrentBag<string>? queryLog, CancellationToken ct,
        Dictionary<string, (string Target, IPAddress? DecoyIp, bool NxDomain)>? cnames = null)
    {
        static byte[] EncodeDnsName(string domain)
        {
            List<byte> buf = [];
            foreach (var lbl in domain.Split('.', StringSplitOptions.RemoveEmptyEntries)) { var b = Encoding.ASCII.GetBytes(lbl); buf.Add((byte)b.Length); buf.AddRange(b); }
            buf.Add(0);
            return [.. buf];
        }
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var recv = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                var req = recv.Buffer;
                if (req.Length < 17) continue;
                int idx = 12;
                List<string> labels = [];
                while (idx < req.Length && req[idx] != 0 && idx + 1 + req[idx] <= req.Length) { labels.Add(Encoding.ASCII.GetString(req, idx + 1, req[idx])); idx += 1 + req[idx]; }
                if (idx >= req.Length || req[idx] != 0 || idx + 5 > req.Length) continue;
                var (qtype, qEnd, qname) = ((req[idx + 1] << 8) | req[idx + 2], idx + 5, string.Join('.', labels));
                queryLog?.Add(qname);
                byte rcode = 0x83, ancount = 0;
                List<byte> tail = [];
                if (records.TryGetValue(qname, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    rcode = 0x80;
                    if (qtype == 1) { ancount = 1; tail.AddRange([0xC0, 0x0C, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, .. ip.GetAddressBytes()]); }
                }
                else if (cnames != null && cnames.TryGetValue(qname, out var cn))
                {
                    rcode = cn.NxDomain ? (byte)0x83 : (byte)0x80;
                    var enc = EncodeDnsName(cn.Target);
                    tail.AddRange([0xC0, 0x0C, 0, 5, 0, 1, 0, 0, 0, 60, (byte)(enc.Length >> 8), (byte)(enc.Length & 0xFF), .. enc]);
                    ancount = 1;
                    if (cn.DecoyIp != null && qtype == 1)
                    {
                        tail.AddRange([.. enc, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, .. cn.DecoyIp.GetAddressBytes()]);
                        ancount = 2;
                    }
                }
                byte[] hdr = [req[0], req[1], 0x81, rcode, 0, 1, 0, ancount, 0, 0, 0, 0];
                byte[] resp = [.. hdr, .. req.AsSpan(12, qEnd - 12), .. tail];
                await udp.SendAsync(resp, resp.Length, recv.RemoteEndPoint).ConfigureAwait(false);
            }
        }
        catch { }
    }

    [Fact]
    public async Task SmartV2_DeadFirstCustomNode_NeverSticksOrReportsOfflineSmartNow()
    {
        // 1. SmartSelectionEngine.ResolveEffectiveSmartNow unit checks
        var inspect = new SmartInspectResponse
        {
            Group = AppConstants.SmartGroup,
            Mode = "balanced",
            Preferred = "",
            Members =
            [
                new SmartMemberTelemetry { Tag = "GCP-Taiwan", Alive = false, Cost = 2500, Samples = 0 },
                new SmartMemberTelemetry { Tag = "Halo-Node", Alive = true, Cost = 42, Samples = 5, EwmaRttMs = 42 },
                new SmartMemberTelemetry { Tag = "Sub-HK-01", Alive = true, Cost = 28, Samples = 8, EwmaRttMs = 28 }
            ],
            Decisions =
            [
                new SmartDecisionEntry { Sequence = 10, Selected = "Halo-Node", Bucket = "example.com" }
            ]
        };
        var qualities = inspect.Members.ToDictionary(m => m.Tag, SmartSelectionEngine.MapMemberQuality, StringComparer.Ordinal);
        Assert.Equal("Halo-Node", SmartSelectionEngine.ResolveEffectiveSmartNow("GCP-Taiwan", inspect, qualities));

        // When latest route decision is also offline, fall back to lowest-cost alive member
        var deadDecisionInspect = new SmartInspectResponse
        {
            Group = AppConstants.SmartGroup,
            Mode = "balanced",
            Preferred = "",
            Members = inspect.Members,
            Decisions = [new SmartDecisionEntry { Sequence = 11, Selected = "GCP-Taiwan", Bucket = "example.com" }]
        };
        Assert.Equal("Sub-HK-01", SmartSelectionEngine.ResolveEffectiveSmartNow("GCP-Taiwan", deadDecisionInspect, qualities));

        // When manually pinned, preserve explicit pin even if offline
        var pinnedInspect = new SmartInspectResponse
        {
            Group = AppConstants.SmartGroup,
            Mode = "balanced",
            Preferred = "GCP-Taiwan",
            Members = inspect.Members,
            Decisions = inspect.Decisions
        };
        Assert.Equal("GCP-Taiwan", SmartSelectionEngine.ResolveEffectiveSmartNow("GCP-Taiwan", pinnedInspect, qualities));

        // 2. CoreConfigBuilder keeps custom local nodes ahead of subscription nodes in Proxy and Auto/Smart/Fallback.
        var orderProfile = new HydratedSubscription
        {
            Id = "order-test",
            Name = "Order Test",
            Nodes =
            [
                new ProxyNode { Name = "GCP-Taiwan", CustomNodeId = "cn-1", Type = "socks5", Server = "127.0.0.1", Port = 1080 },
                new ProxyNode { Name = "Sub-HK-01", Type = "socks5", Server = "127.0.0.1", Port = 1081 },
                new ProxyNode { Name = "Sub-JP-01", Type = "socks5", Server = "127.0.0.1", Port = 1082 }
            ]
        };
        var orderBuilt = CoreConfigBuilder.Build(orderProfile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings(),
            Selected = AppConstants.SmartGroup,
            ClashApiSecret = "test-secret",
            KernelSmart = true,
            KernelSmartMode = true,
            HasGeoData = false
        });
        static List<string> ReadGroupProxies(string yaml, string groupName)
        {
            var doc = new YamlDotNet.RepresentationModel.YamlStream();
            doc.Load(new StringReader(yaml));
            var root = (YamlDotNet.RepresentationModel.YamlMappingNode)doc.Documents[0].RootNode;
            var groups = (YamlDotNet.RepresentationModel.YamlSequenceNode)root.Children["proxy-groups"];
            foreach (YamlDotNet.RepresentationModel.YamlMappingNode g in groups)
            {
                if (g.Children["name"].ToString() != groupName) continue;
                var px = (YamlDotNet.RepresentationModel.YamlSequenceNode)g.Children["proxies"];
                return [.. px.Select(static n => n.ToString())];
            }
            return [];
        }
        var proxyMembers = ReadGroupProxies(orderBuilt.Yaml, AppConstants.ProxyGroup);
        Assert.True(proxyMembers.IndexOf("GCP-Taiwan") < proxyMembers.IndexOf("Sub-HK-01"));
        foreach (var pool in new[] { AppConstants.AutoGroup, AppConstants.SmartGroup, AppConstants.FallbackGroup })
        {
            var members = ReadGroupProxies(orderBuilt.Yaml, pool);
            Assert.Equal(["GCP-Taiwan", "Sub-HK-01", "Sub-JP-01"], members);
        }

        // 3. Live isolated fletch.exe: half-dead first node (0-byte EOF after CONNECT, plus hang drop)
        //    and /delay timeout must never trap Smart .now on GCP-Taiwan.
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc), "Built fletch.exe not found in bin/fletch/fletch.exe");
        var store = new AppStore(_tempDir);
        using var core = new CoreManager(store, bundledBinDirectory: Path.Combine(_tempDir, "empty-bin"));
        Directory.CreateDirectory(core.FletchDirectory);
        File.Copy(fletchSrc!, Path.Combine(core.FletchDirectory, AppConstants.FletchBinaryName), overwrite: true);

        var coreVer = await core.GetCoreVersionAsync();
        Assert.False(string.IsNullOrWhiteSpace(coreVer));
        if (!Version.TryParse(coreVer!.Split('-')[0], out var fv) || fv < new Version(0, 22, 2))
            return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var httpTarget = new TcpListener(IPAddress.Loopback, 0);
        httpTarget.Start();
        var httpPort = ((IPEndPoint)httpTarget.LocalEndpoint).Port;
        _ = RunLocalHttpTargetAsync(httpTarget, cts.Token);

        using var liveSocks = new TcpListener(IPAddress.Loopback, 0);
        liveSocks.Start();
        var livePort = ((IPEndPoint)liveSocks.LocalEndpoint).Port;
        _ = RunMinimalSocks5ForwarderAsync(liveSocks, httpPort, cts.Token);

        static async Task RunHalfDeadSocks5Async(TcpListener listener, bool hangInsteadOfEof, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (client)
                            await using (var s = client.GetStream())
                            {
                                var buf = new byte[256];
                                var n = await s.ReadAsync(buf, ct).ConfigureAwait(false);
                                if (n < 2) return;
                                await s.WriteAsync(new byte[] { 0x05, 0x00 }, ct).ConfigureAwait(false);
                                n = await s.ReadAsync(buf, ct).ConfigureAwait(false);
                                if (n < 4) return;
                                byte[] reply = [0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 80];
                                await s.WriteAsync(reply, ct).ConfigureAwait(false);
                                // Consume HTTP request then EOF or blackhole hang
                                _ = await s.ReadAsync(buf, ct).ConfigureAwait(false);
                                if (hangInsteadOfEof) await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                            }
                        }
                        catch { }
                    }, ct);
                }
            }
            catch { }
        }

        using var eofSocks = new TcpListener(IPAddress.Loopback, 0);
        eofSocks.Start();
        var eofPort = ((IPEndPoint)eofSocks.LocalEndpoint).Port;
        _ = RunHalfDeadSocks5Async(eofSocks, hangInsteadOfEof: false, cts.Token);

        using var hangSocks = new TcpListener(IPAddress.Loopback, 0);
        hangSocks.Start();
        var hangPort = ((IPEndPoint)hangSocks.LocalEndpoint).Port;
        _ = RunHalfDeadSocks5Async(hangSocks, hangInsteadOfEof: true, cts.Token);

        var mixedPort = AllocateFreePort();
        var apiPort = AllocateFreePort();
        var testUrl = $"http://127.0.0.1:{httpPort}/generate_204";
        var settings = store.UpdateSettings(s =>
        {
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiPort;
            s.EnableTun = false;
            s.ClashMode = "rule";
            s.SmartMode = "balanced";
            s.TestUrl = testUrl;
            s.BlockQuic = false;
        });

        // Deliberately put half-dead nodes BEFORE Live-Socks with no CustomNodeId so we test pure kernel resilience
        var liveProf = new HydratedSubscription
        {
            Id = "smart-half-dead",
            Name = "Smart Half-Dead",
            Nodes =
            [
                new ProxyNode { Name = "GCP-Taiwan-EOF", Type = "socks5", Server = "127.0.0.1", Port = eofPort },
                new ProxyNode { Name = "GCP-Taiwan-Hang", Type = "socks5", Server = "127.0.0.1", Port = hangPort },
                new ProxyNode { Name = "Live-Socks", Type = "socks5", Server = "127.0.0.1", Port = livePort }
            ]
        };
        var liveBuilt = CoreConfigBuilder.Build(liveProf, new CoreConfigBuildOptions
        {
            Settings = settings,
            Selected = AppConstants.SmartGroup,
            ClashApiSecret = core.ClashApiSecret,
            KernelSmart = true,
            KernelSmartMode = true,
            HasGeoData = false
        });

        using var api = new ClashApiClient();
        api.Configure(apiPort, core.ClashApiSecret);
        await core.StartAsync(liveBuilt.Yaml, mixedPort, apiPort, enableTun: false, api, cts.Token);
        try
        {
            await api.SelectProxyAsync(AppConstants.ProxyGroup, AppConstants.SmartGroup, cts.Token);

            // Cold unprobed traffic: even without any prior /delay probe, EOF/hang drops must penalize
            // half-dead nodes and self-heal Smart onto Live-Socks within a few attempts.
            using var coldHttp = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = true,
                Proxy = new WebProxy($"http://127.0.0.1:{mixedPort}"),
                ConnectTimeout = TimeSpan.FromSeconds(2)
            }, disposeHandler: true)
            { Timeout = TimeSpan.FromMilliseconds(1200) };
            string? coldBody = null;
            for (var attempt = 0; attempt < 4 && coldBody == null; attempt++)
            {
                try
                {
                    coldBody = await coldHttp.GetStringAsync($"http://cold-unprobed.example:{httpPort}/echo", cts.Token);
                }
                catch { }
            }
            Assert.Equal("fletch-rust-kernel-ok", coldBody);

            // Delay probe fails on half-dead nodes and succeeds on Live-Socks -> .now MUST report Live-Socks
            // even after prior traffic attempts on those nodes.
            var liveDelay = await api.TestNodeDelayAsync("Live-Socks", testUrl, 2000, force: true, ct: cts.Token);
            Assert.True(liveDelay is > 0, $"Expected Live-Socks delay > 0, got {liveDelay}");
            _ = await api.TestNodeDelayAsync("GCP-Taiwan-EOF", testUrl, 1000, force: true, ct: cts.Token);
            _ = await api.TestNodeDelayAsync("GCP-Taiwan-Hang", testUrl, 1000, force: true, ct: cts.Token);

            var smartAfterProbe = await api.GetProxyGroupAsync(AppConstants.SmartGroup, cts.Token);
            Assert.Equal("Live-Socks", smartAfterProbe?.Now);

            var snap = await api.GetSmartInspectAsync(AppConstants.SmartGroup, 16, cts.Token);
            Assert.NotNull(snap);
            Assert.False(snap!.Members.Single(m => m.Tag == "GCP-Taiwan-EOF").Alive);
            Assert.False(snap.Members.Single(m => m.Tag == "GCP-Taiwan-Hang").Alive);
            Assert.True(snap.Members.Single(m => m.Tag == "Live-Socks").Alive);

            // End-to-end request via Smart must succeed through Live-Socks
            using var http = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = true,
                Proxy = new WebProxy($"http://127.0.0.1:{mixedPort}"),
                ConnectTimeout = TimeSpan.FromSeconds(5)
            }, disposeHandler: true)
            { Timeout = TimeSpan.FromSeconds(5) };
            var body = await http.GetStringAsync($"http://smart-halfdead.example:{httpPort}/echo", cts.Token);
            Assert.Equal("fletch-rust-kernel-ok", body);
        }
        finally
        {
            await core.StopAsync();
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
