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
using Dart.Core.Storage;
using Xunit;

namespace Dart.Tests;

public sealed class DualKernelIntegrationTests : IDisposable
{
    private readonly string _tempDir;

    public DualKernelIntegrationTests()
    {
        _tempDir = Path.Combine(AppContext.BaseDirectory, "test-dualkernel-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void AppSettings_AppStore_And_BackupService_PreserveMihomoAndFletch_NormalizeRetiredCores()
    {
        var fletchSettings = new AppSettings { CoreType = AppConstants.CoreTypeFletch };
        Assert.Equal(AppConstants.CoreTypeFletch, fletchSettings.Clone().CoreType);

        var mihomoSettings = new AppSettings { CoreType = AppConstants.CoreTypeMihomo };
        Assert.Equal(AppConstants.CoreTypeMihomo, mihomoSettings.Clone().CoreType);

        var defaultSettings = new AppSettings();
        Assert.Equal(AppConstants.CoreTypeFletch, defaultSettings.CoreType);

        var retired = new AppSettings { CoreType = "sing-box" };
        Assert.True(AppStore.RepairSettings(retired));
        Assert.Equal(AppConstants.CoreTypeFletch, retired.CoreType);

        var validFletch = new AppSettings { CoreType = AppConstants.CoreTypeFletch };
        Assert.False(AppStore.RepairSettings(validFletch));
        Assert.Equal(AppConstants.CoreTypeFletch, validFletch.CoreType);

        var store = new AppStore(_tempDir);
        store.UpdateSettings(s => s.CoreType = AppConstants.CoreTypeFletch);
        Assert.Equal(AppConstants.CoreTypeFletch, store.GetSettings().CoreType);

        var history = new ProfileHistoryStore(_tempDir);
        var backups = new BackupService(store, history);
        var backupPath = Path.Combine(_tempDir, "dual-core-backup.json");
        backups.ExportBackup(backupPath);

        store.UpdateSettings(s => s.CoreType = AppConstants.CoreTypeMihomo);
        var summary = backups.SelectBackupFile(backupPath);
        Assert.Equal(AppConstants.CoreTypeFletch, summary.CoreType);

        backups.RestoreSelectedBackup(summary.Token);
        Assert.Equal(AppConstants.CoreTypeFletch, store.GetSettings().CoreType);
    }

    [Fact]
    public void ElevatedTunHelper_PermitsMihomoAndFletch_RejectsArbitraryBinaries()
    {
        var rtDir = Path.Combine(_tempDir, "rt");
        var mihomoDir = Path.Combine(rtDir, "mihomo");
        var fletchDir = Path.Combine(rtDir, "fletch");
        var pinnedDir = Path.Combine(_tempDir, "protected");
        Directory.CreateDirectory(mihomoDir);
        Directory.CreateDirectory(fletchDir);
        Directory.CreateDirectory(pinnedDir);

        var cfg = Path.Combine(mihomoDir, "config.yaml");
        var mihomoBin = Path.Combine(mihomoDir, AppConstants.MihomoBinaryName);
        var fletchBin = Path.Combine(fletchDir, AppConstants.FletchBinaryName);
        var evilBin = Path.Combine(fletchDir, "evil.exe");
        var pinnedMihomo = Path.Combine(pinnedDir, AppConstants.MihomoBinaryName);
        var pinnedFletch = Path.Combine(pinnedDir, AppConstants.FletchBinaryName);
        var pinnedCmd = Path.Combine(pinnedDir, "cmd.exe");

        File.WriteAllText(cfg, "mixed-port: 7890\n");
        File.WriteAllText(mihomoBin, "stub");
        File.WriteAllText(fletchBin, "stub");
        File.WriteAllText(evilBin, "stub");
        File.WriteAllText(pinnedMihomo, "pinned-mihomo");
        File.WriteAllText(pinnedFletch, "pinned-fletch");
        File.WriteAllText(pinnedCmd, "pinned-cmd");

        // Standalone mode: both mihomo.exe and fletch.exe are allowed; evil.exe is rejected
        Assert.True(ElevatedTunHelperServer.ValidateStartRequest(new TunHelperStartRequest
        {
            CoreType = AppConstants.CoreTypeMihomo,
            BinPath = mihomoBin,
            ConfigYamlPath = cfg,
            CoreDataDirectory = mihomoDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, out _));

        Assert.True(ElevatedTunHelperServer.ValidateStartRequest(new TunHelperStartRequest
        {
            CoreType = AppConstants.CoreTypeFletch,
            BinPath = fletchBin,
            ConfigYamlPath = cfg,
            CoreDataDirectory = mihomoDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, out _));

        Assert.False(ElevatedTunHelperServer.ValidateStartRequest(new TunHelperStartRequest
        {
            CoreType = AppConstants.CoreTypeFletch,
            BinPath = evilBin,
            ConfigYamlPath = cfg,
            CoreDataDirectory = mihomoDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        }, out _));

        // Pinned LocalSystem service mode: client BinPath is ignored; CoreType selects pinned mihomo.exe or fletch.exe
        var fletchReq = new TunHelperStartRequest
        {
            CoreType = AppConstants.CoreTypeFletch,
            BinPath = evilBin,
            ConfigYamlPath = cfg,
            CoreDataDirectory = mihomoDir,
            RuntimeDirectory = rtDir,
            EnableTun = true
        };
        Assert.True(ElevatedTunHelperServer.ValidateStartRequest(fletchReq, pinnedMihomo, out _));
        Assert.Equal(Path.GetFullPath(pinnedFletch), ElevatedTunHelperServer.ResolveEffectiveCoreBinaryPath(fletchReq, pinnedMihomo));

        // Bad pinned path (cmd.exe) must still be rejected regardless of CoreType
        Assert.False(ElevatedTunHelperServer.ValidateStartRequest(fletchReq, pinnedCmd, out _));
    }

    [Fact]
    public async Task LiveFletchKernel_EndToEnd_NativeJsonLogs_SmartFailover_FletchApi_And_DialFeedback()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc),
            $"Built fletch.exe not found; expected in bin/fletch/fletch.exe");

        var store = new AppStore(_tempDir);
        store.UpdateSettings(s => s.CoreType = AppConstants.CoreTypeFletch);

        using var core = new CoreManager(store, bundledBinDirectory: Path.Combine(_tempDir, "empty-bin"));
        Directory.CreateDirectory(core.FletchDirectory);
        var stagedBin = Path.Combine(core.FletchDirectory, AppConstants.FletchBinaryName);
        File.Copy(fletchSrc!, stagedBin, overwrite: true);

        Assert.Equal(AppConstants.CoreTypeFletch, core.ActiveCoreType);
        Assert.Equal(stagedBin, core.ResolveBinaryPath(bypassCache: true));

        // 1. Independent Fletch version (clean semver, no fake -dart.4 suffix) & native Smart capability probe
        var ver = await core.GetCoreVersionAsync();
        Assert.NotNull(ver);
        Assert.Matches(@"^\d+\.\d+\.\d+$", ver!);
        Assert.DoesNotContain("-dart", ver!, StringComparison.OrdinalIgnoreCase);

        var (kSmart, kSmartMode) = await core.ProbeKernelSmartCapabilityAsync();
        Assert.True(kSmart);
        Assert.True(kSmartMode);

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

        var deadPort = AllocateFreePort();
        var mixedPort = AllocateFreePort();
        var apiPort = AllocateFreePort();

        var testUrl = $"http://127.0.0.1:{httpTargetPort}/generate_204";
        var settings = store.UpdateSettings(s =>
        {
            s.CoreType = AppConstants.CoreTypeFletch;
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
            KernelSmart = kSmart,
            KernelSmartMode = kSmartMode,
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

            // Verify structured NDJSON logs were parsed into clean [component] message lines (no Mihomo time="..." clutter!)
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

            // 6. Verify native /fletch/dial-feedback endpoint
            var feedback = await api.GetDialFeedbackAsync(0, cts.Token, useFletchEndpoint: true);
            Assert.NotNull(feedback);
            Assert.NotNull(feedback!.Events);
            Assert.Contains(feedback.Events!, e =>
                e.Group == AppConstants.SmartGroup &&
                e.Proxy == "Dead-Socks" &&
                !e.Success &&
                !string.IsNullOrWhiteSpace(e.Phase));
            Assert.Contains(feedback.Events!, e =>
                e.Group == AppConstants.SmartGroup &&
                e.Proxy == "Live-Socks" &&
                e.Success &&
                !string.IsNullOrWhiteSpace(e.Phase));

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
    public void LogLevelNormalization_And_ConfigMapping_SupportsSilentAndDualCores()
    {
        Assert.Equal("silent", AppConstants.NormalizeLogLevel("silent"));
        Assert.Equal("silent", AppConstants.NormalizeLogLevel("off"));
        Assert.Equal("warn", AppConstants.NormalizeLogLevel("warning"));
        Assert.Equal("warn", AppConstants.NormalizeLogLevel("WARN"));
        Assert.Equal("info", AppConstants.NormalizeLogLevel("unknown-value"));

        Assert.Equal("warning", AppConstants.ToKernelLogLevel("warn", AppConstants.CoreTypeFletch));
        Assert.Equal("warning", AppConstants.ToKernelLogLevel("warn", AppConstants.CoreTypeMihomo));
        Assert.Equal("trace", AppConstants.ToKernelLogLevel("trace", AppConstants.CoreTypeFletch));
        Assert.Equal("debug", AppConstants.ToKernelLogLevel("trace", AppConstants.CoreTypeMihomo));
        Assert.Equal("silent", AppConstants.ToKernelLogLevel("silent", AppConstants.CoreTypeFletch));
        Assert.Equal("silent", AppConstants.ToKernelLogLevel("silent", AppConstants.CoreTypeMihomo));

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

        var mihomoWarnYaml = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { CoreType = AppConstants.CoreTypeMihomo, LogLevel = "warn", BlockQuic = false },
            HasGeoData = false
        }).Yaml;
        Assert.Contains("log-level: warning", mihomoWarnYaml);

        var mihomoTraceYaml = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { CoreType = AppConstants.CoreTypeMihomo, LogLevel = "trace", BlockQuic = false },
            HasGeoData = false
        }).Yaml;
        Assert.Contains("log-level: debug", mihomoTraceYaml);

        var fletchSilentYaml = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { CoreType = AppConstants.CoreTypeFletch, LogLevel = "silent", BlockQuic = false },
            HasGeoData = false
        }).Yaml;
        Assert.Contains("log-level: silent", fletchSilentYaml);
    }

    [Fact]
    public async Task FletchProtocolFilter_DropsUnsupportedProtocolsAndVlessFeatures_KeepsTier1AndMihomoIntact()
    {
        var rawRealityProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"name":"VLESS-Raw-Reality","type":"vless","server":"1.1.1.1","port":443,"uuid":"11111111-1111-1111-1111-111111111111","tls":true,"reality-opts":{"public-key":"pub123","short-id":"abcd"}}""")!;
        var rawVisionProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"name":"VLESS-Raw-Vision","type":"vless","server":"1.1.1.2","port":443,"uuid":"11111111-1111-1111-1111-111111111111","tls":true,"flow":"xtls-rprx-vision"}""")!;
        var rawWgProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"name":"WG-Node","type":"wireguard","server":"2.2.2.2","port":51820,"ip":"10.0.0.2","private-key":"priv","public-key":"pub"}""")!;
        var rawSnellProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"name":"Snell-Node","type":"snell","server":"2.2.2.3","port":443,"psk":"secret","version":4}""")!;
        var rawSsrProxy = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"name":"SSR-Node","type":"ssr","server":"2.2.2.4","port":443,"cipher":"aes-256-cfb","password":"pw","obfs":"plain","protocol":"origin"}""")!;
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
                // Supported Tier-1 protocols
                new ProxyNode { Name = "SS-GCM", Type = "ss", Server = "10.0.0.1", Port = 8388, Cipher = "aes-256-gcm", Password = "pass" },
                new ProxyNode { Name = "SS-2022", Type = "ss", Server = "10.0.0.2", Port = 8388, Cipher = "2022-blake3-aes-128-gcm", Password = "AAAAAAAAAAAAAAAAAAAAAA==" },
                new ProxyNode { Name = "Trojan-TLS", Type = "trojan", Server = "10.0.0.3", Port = 443, Password = "pw", Servername = "example.com" },
                new ProxyNode { Name = "VLESS-WS-TLS", Type = "vless", Server = "10.0.0.4", Port = 443, Uuid = "11111111-1111-1111-1111-111111111111", Tls = true, Network = "ws", Servername = "example.com" },
                new ProxyNode { Name = "VMess-AEAD", Type = "vmess", Server = "10.0.0.5", Port = 443, Uuid = "22222222-2222-2222-2222-222222222222", AlterId = 0, Cipher = "auto", Tls = true },
                new ProxyNode { Name = "AnyTLS-Node", Type = "anytls", Server = "10.0.0.6", Port = 443, Password = "pw", Servername = "example.com" },
                new ProxyNode { Name = "Hy2-Node", Type = "hysteria2", Server = "10.0.0.7", Port = 443, Password = "pw", Servername = "example.com" },
                new ProxyNode { Name = "TUIC-Node", Type = "tuic", Server = "10.0.0.8", Port = 443, Uuid = "33333333-3333-3333-3333-333333333333", Password = "pw", Servername = "example.com" },
                new ProxyNode { Name = "SOCKS5-Node", Type = "socks", Server = "10.0.0.9", Port = 1080 },

                // Unsupported on Fletch (must be dropped and counted)
                new ProxyNode
                {
                    Name = "VLESS-Typed-Reality",
                    Type = "vless",
                    Server = "10.0.1.1",
                    Port = 443,
                    Uuid = "11111111-1111-1111-1111-111111111111",
                    Tls = true,
                    Reality = new RealityOptions { PublicKey = "pubkey", ShortId = "1234" }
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
                    Flow = "xtls-rprx-vision"
                },
                new ProxyNode { Name = "VLESS-Raw-Vision", Type = "vless", Server = "1.1.1.2", Port = 443, RawProxy = rawVisionProxy },
                new ProxyNode { Name = "WG-Node", Type = "wireguard", Server = "2.2.2.2", Port = 51820, RawProxy = rawWgProxy },
                new ProxyNode { Name = "Snell-Node", Type = "snell", Server = "2.2.2.3", Port = 443, RawProxy = rawSnellProxy },
                new ProxyNode { Name = "SSR-Node", Type = "ssr", Server = "2.2.2.4", Port = 443, RawProxy = rawSsrProxy },
                new ProxyNode { Name = "Mieru-Node", Type = "mieru", Server = "2.2.2.5", Port = 443, RawProxy = rawMieruProxy },
                new ProxyNode { Name = "SSH-Node", Type = "ssh", Server = "2.2.2.6", Port = 22, RawProxy = rawSshProxy },
                new ProxyNode { Name = "SS-Legacy-RC4", Type = "ss", Server = "10.0.1.9", Port = 8388, Cipher = "rc4-md5", Password = "pw" }
            ]
        };

        // 1. Under Fletch: only the 9 Tier-1 nodes survive; 10 incompatible nodes are dropped
        var fletchBuilt = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { CoreType = AppConstants.CoreTypeFletch, BlockQuic = false },
            HasGeoData = false,
            KernelSmart = true,
            KernelSmartMode = true
        });

        Assert.Equal(9, fletchBuilt.GeneratedNodes);
        Assert.Equal(10, fletchBuilt.DroppedNodes);
        Assert.Equal(10, fletchBuilt.IncompatibleNodes);
        Assert.Contains("vless-reality", fletchBuilt.IncompatibleReasons);
        Assert.Contains("vless-vision", fletchBuilt.IncompatibleReasons);
        Assert.Contains("protocol:wireguard", fletchBuilt.IncompatibleReasons);
        Assert.Contains("protocol:snell", fletchBuilt.IncompatibleReasons);
        Assert.Contains("protocol:ssr", fletchBuilt.IncompatibleReasons);
        Assert.Contains("protocol:mieru", fletchBuilt.IncompatibleReasons);
        Assert.Contains("protocol:ssh", fletchBuilt.IncompatibleReasons);
        Assert.Contains("ss-cipher:rc4-md5", fletchBuilt.IncompatibleReasons);

        Assert.Contains("SS-2022", fletchBuilt.Yaml);
        Assert.Contains("VLESS-WS-TLS", fletchBuilt.Yaml);
        Assert.Contains("AnyTLS-Node", fletchBuilt.Yaml);
        Assert.Contains("Hy2-Node", fletchBuilt.Yaml);
        Assert.Contains("TUIC-Node", fletchBuilt.Yaml);
        Assert.DoesNotContain("VLESS-Typed-Reality", fletchBuilt.Yaml);
        Assert.DoesNotContain("VLESS-Raw-Reality", fletchBuilt.Yaml);
        Assert.DoesNotContain("VLESS-Typed-Vision", fletchBuilt.Yaml);
        Assert.DoesNotContain("VLESS-Raw-Vision", fletchBuilt.Yaml);
        Assert.DoesNotContain("WG-Node", fletchBuilt.Yaml);
        Assert.DoesNotContain("Snell-Node", fletchBuilt.Yaml);
        Assert.DoesNotContain("SSR-Node", fletchBuilt.Yaml);
        Assert.DoesNotContain("Mieru-Node", fletchBuilt.Yaml);
        Assert.DoesNotContain("SSH-Node", fletchBuilt.Yaml);
        Assert.DoesNotContain("SS-Legacy-RC4", fletchBuilt.Yaml);

        // Verify filtered YAML passes real fletch.exe --check
        var fletchSrc = ResolveBuiltFletchBinary();
        if (fletchSrc != null && File.Exists(fletchSrc))
        {
            var store = new AppStore(_tempDir);
            store.UpdateSettings(s => s.CoreType = AppConstants.CoreTypeFletch);
            using var core = new CoreManager(store, bundledBinDirectory: Path.Combine(_tempDir, "empty-bin"));
            Directory.CreateDirectory(core.FletchDirectory);
            File.Copy(fletchSrc, Path.Combine(core.FletchDirectory, AppConstants.FletchBinaryName), overwrite: true);
            var (ok, checkMsg) = await core.ValidateConfigYamlAsync(fletchBuilt.Yaml);
            Assert.True(ok, $"Filtered Fletch config failed --check: {checkMsg}");
        }

        // 2. Under Mihomo: all 19 nodes are preserved untouched
        var mihomoBuilt = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { CoreType = AppConstants.CoreTypeMihomo, BlockQuic = false },
            HasGeoData = false
        });
        Assert.Equal(19, mihomoBuilt.GeneratedNodes);
        Assert.Equal(0, mihomoBuilt.DroppedNodes);
        Assert.Equal(0, mihomoBuilt.IncompatibleNodes);
        Assert.Contains("VLESS-Typed-Reality", mihomoBuilt.Yaml);
        Assert.Contains("WG-Node", mihomoBuilt.Yaml);

        // 3. Profile containing ONLY Fletch-incompatible nodes throws clear actionable message
        var onlyUnsupported = new HydratedSubscription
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
                    Reality = new RealityOptions { PublicKey = "pubkey", ShortId = "1234" }
                }
            ]
        };
        var ex = Assert.Throws<InvalidOperationException>(() => CoreConfigBuilder.Build(onlyUnsupported, new CoreConfigBuildOptions
        {
            Settings = new AppSettings { CoreType = AppConstants.CoreTypeFletch, Language = "en" },
            HasGeoData = false
        }));
        Assert.Contains("Fletch", ex.Message);
        Assert.Contains("Mihomo", ex.Message);
    }

    [Fact]
    public async Task FletchGeoData_OfflineCompile_Inspect_Inventory_And_LiveHotReloadMmap()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc),
            "Built fletch.exe not found; expected in bin/fletch/fletch.exe");

        var store = new AppStore(_tempDir);
        store.UpdateSettings(s => s.CoreType = AppConstants.CoreTypeFletch);

        using var core = new CoreManager(store, bundledBinDirectory: Path.Combine(_tempDir, "empty-bin"));
        Directory.CreateDirectory(core.FletchDirectory);
        File.Copy(fletchSrc!, Path.Combine(core.FletchDirectory, AppConstants.FletchBinaryName), overwrite: true);

        // Write valid synthetic protobuf geoip.dat and geosite.dat (> 1024 bytes so IsValidGeoDataFile accepts them)
        var geoipPath = Path.Combine(core.CoreDataDirectory, "geoip.dat");
        var geositePath = Path.Combine(core.CoreDataDirectory, "geosite.dat");
        WriteSyntheticGeoIpDat(geoipPath, ["CN", "US", "JP"]);
        WriteSyntheticGeoSiteDat(geositePath, ["cn", "google", "category-ads-all"]);

        Assert.True(FileUtils.IsValidGeoDataFile(geoipPath));
        Assert.True(FileUtils.IsValidGeoDataFile(geositePath));
        Assert.True(core.IsFletchGeoDataStaleOrMissing());

        // 1. Before compile: inventory reports fletch.fgd as missing
        var invBefore = core.GetGeoDataInventory();
        var fgdBefore = Assert.Single(invBefore, f => f.Name == AppConstants.FletchGeoDataFileName);
        Assert.Equal("missing", fgdBefore.Status);

        // 2. Offline CLI compile + inspect + inventory verification
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var offlineStats = await core.CompileFletchGeoDataOfflineAsync(ct: cts.Token);
        Assert.True(offlineStats.FileSize >= 64);
        Assert.Equal(3, offlineStats.GeositeCategories);
        Assert.Equal(3, offlineStats.GeoipCategories);
        Assert.True(FileUtils.IsValidFletchGeoFile(core.FletchGeoDataPath));
        Assert.False(core.IsFletchGeoDataStaleOrMissing());

        var inspect = await core.InspectFletchGeoDataAsync(ct: cts.Token);
        Assert.True(inspect.Crc32Ok);
        Assert.True(inspect.IsMmap);
        Assert.Equal(3, inspect.GeositeCategories);
        Assert.Equal(3, inspect.GeoipCategories);

        var invAfter = core.GetGeoDataInventory();
        var fgdAfter = Assert.Single(invAfter, f => f.Name == AppConstants.FletchGeoDataFileName);
        Assert.Equal("compiled", fgdAfter.Status);
        Assert.Equal(3, fgdAfter.GeositeCategories);
        Assert.Equal(3, fgdAfter.GeoipCategories);

        // Touch geosite.dat forward -> inventory detects stale .fgd
        File.SetLastWriteTimeUtc(geositePath, DateTime.UtcNow.AddSeconds(15));
        Assert.True(core.IsFletchGeoDataStaleOrMissing());
        var invStale = core.GetGeoDataInventory();
        Assert.Equal("stale", Assert.Single(invStale, f => f.Name == AppConstants.FletchGeoDataFileName).Status);

        // 3. Delete fletch.fgd so live Fletch boots into dat-lazy, then hot-compile via POST /fletch/geodata/compile
        FileUtils.TryDelete(core.FletchGeoDataPath);
        File.SetLastWriteTimeUtc(geositePath, DateTime.UtcNow);

        var mixedPort = AllocateFreePort();
        var apiPort = AllocateFreePort();
        var settings = store.UpdateSettings(s =>
        {
            s.CoreType = AppConstants.CoreTypeFletch;
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiPort;
            s.EnableTun = false;
            s.BlockQuic = false;
        });

        var profile = new HydratedSubscription
        {
            Id = "fgd-hot-reload",
            Name = "FGD Hot Reload",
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
            var infoBefore = await api.GetFletchInfoAsync(cts.Token);
            Assert.NotNull(infoBefore);
            Assert.Equal("dat-lazy", infoBefore!.GeodataBackend);

            // Live hot compile #1: dat-lazy -> fgd-mmap
            var hot1 = await api.CompileFletchGeoDataAsync(cts.Token);
            Assert.True(hot1.FileSize >= 64);
            Assert.Equal(3, hot1.GeositeCategories);
            Assert.Equal(3, hot1.GeoipCategories);

            var infoHot1 = await api.GetFletchInfoAsync(cts.Token);
            Assert.NotNull(infoHot1);
            Assert.Equal("fgd-mmap", infoHot1!.GeodataBackend);
            Assert.Equal(3, infoHot1.FgdGeositeCategories);
            Assert.Equal(3, infoHot1.FgdGeoipCategories);

            // Live hot compile #2: replace geosite.dat while fgd-mmap is actively mapped, then re-compile atomically
            WriteSyntheticGeoSiteDat(geositePath, ["cn", "google", "category-ads-all", "openai"]);
            var hot2 = await api.CompileFletchGeoDataAsync(cts.Token);
            Assert.Equal(4, hot2.GeositeCategories);

            var infoHot2 = await api.GetFletchInfoAsync(cts.Token);
            Assert.NotNull(infoHot2);
            Assert.Equal("fgd-mmap", infoHot2!.GeodataBackend);
            Assert.Equal(4, infoHot2.FgdGeositeCategories);
        }
        finally
        {
            await core.StopAsync();
        }
        // Verify graceful stdin shutdown ran cleanly instead of forced TerminateProcess
        Assert.Contains(core.GetRecentLogs(), l => l.Line.Contains("Fletch stopped cleanly", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FletchDiagnostics_ConfigCheck_SupportBundle_And_MihomoUpdaterGuard()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc),
            "Built fletch.exe not found; expected in bin/fletch/fletch.exe");

        var ctrlDir = Path.Combine(_tempDir, "ctrl");
        using var ctrl = new DartController(ctrlDir);
        ctrl.Store.UpdateSettings(s =>
        {
            s.CoreType = AppConstants.CoreTypeFletch;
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
                    Name = "Skipped-Reality",
                    Type = "vless",
                    Server = "10.0.0.1",
                    Port = 443,
                    Uuid = "11111111-1111-1111-1111-111111111111",
                    Tls = true,
                    Reality = new RealityOptions { PublicKey = "pub", ShortId = "ab" }
                }
            ]
        };
        ctrl.Store.SaveSubscription(sub, makeActiveIfNone: true);

        // 1. Updater must refuse to download/overwrite Mihomo releases when Fletch core is active
        var guardEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ctrl.UpdateCoreSafelyAsync("custom"));
        Assert.Contains("Fletch", guardEx.Message);
        Assert.Contains("Mihomo", guardEx.Message);

        // 2. ConfigCheckResult reports Fletch core + incompatible node skip metadata and passes --check
        var check = await ctrl.Toolbox.CheckConfigAsync();
        Assert.Equal(AppConstants.CoreTypeFletch, check.CoreType);
        Assert.Equal("pass", check.ValidationStatus);
        Assert.Equal(1, check.GeneratedNodes);
        Assert.Equal(1, check.DroppedNodes);
        Assert.Equal(1, check.IncompatibleNodes);
        Assert.Contains("vless-reality", check.IncompatibleReasons);

        // 3. Network diagnostics report Fletch engine + geodataBackend check (no hardcoded Mihomo string)
        var diag = await ctrl.Toolbox.RunNetworkDiagnosticsAsync(systemProxyEnabled: false);
        Assert.Equal(AppConstants.CoreTypeFletch, diag.CoreType);
        var coreCheck = Assert.Single(diag.Checks, c => c.Id == "coreInstalled");
        Assert.Equal("pass", coreCheck.Status);
        Assert.Contains("Fletch", coreCheck.Detail);
        Assert.DoesNotContain("Mihomo", coreCheck.Detail);
        Assert.Contains(diag.Checks, c => c.Id == "geodataBackend");

        // 4. Support bundle records core = "Fletch" and coreType = "fletch"
        var bundlePath = Path.Combine(_tempDir, "fletch-support-bundle.json");
        await ctrl.Toolbox.ExportDiagnosticBundleAsync(bundlePath, systemProxyOn: false);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(bundlePath));
        var runtimeObj = doc.RootElement.GetProperty("runtime");
        Assert.Equal("Fletch", runtimeObj.GetProperty("core").GetString());
        Assert.Equal("fletch", runtimeObj.GetProperty("coreType").GetString());
        Assert.Equal("fletch", doc.RootElement.GetProperty("settings").GetProperty("coreType").GetString());
    }

    [Fact]
    public async Task DartController_FletchStart_AutoCompilesFgdMmap_And_CompileFletchGeoDataAsync_HotReloads()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc),
            "Built fletch.exe not found; expected in bin/fletch/fletch.exe");

        var ctrlDir = Path.Combine(_tempDir, "ctrl-fgd");
        using var ctrl = new DartController(ctrlDir);
        var mixedPort = AllocateFreePort();
        var apiPort = AllocateFreePort();
        ctrl.Store.UpdateSettings(s =>
        {
            s.CoreType = AppConstants.CoreTypeFletch;
            s.MixedPort = mixedPort;
            s.ClashApiPort = apiPort;
            s.EnableTun = false;
            s.AutoSetSystemProxy = false;
            s.BlockQuic = false;
        });

        Directory.CreateDirectory(ctrl.Core.FletchDirectory);
        File.Copy(fletchSrc!, Path.Combine(ctrl.Core.FletchDirectory, AppConstants.FletchBinaryName), overwrite: true);
        ctrl.Core.InvalidateBinaryCache();

        var geoipPath = Path.Combine(ctrl.Core.CoreDataDirectory, "geoip.dat");
        var geositePath = Path.Combine(ctrl.Core.CoreDataDirectory, "geosite.dat");
        WriteSyntheticGeoIpDat(geoipPath, ["CN", "US"]);
        WriteSyntheticGeoSiteDat(geositePath, ["cn", "google"]);
        FileUtils.TryDelete(ctrl.Core.FletchGeoDataPath);

        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "ctrl-fgd-sub",
            Name = "FGD Auto Start",
            Nodes = [new ProxyNode { Name = "Socks-1", Type = "socks", Server = "127.0.0.1", Port = AllocateFreePort() }]
        }, makeActiveIfNone: true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // 1. Offline manual compile when stopped -> HotReloaded = false
        var (offlineRes, offlineHot) = await ctrl.CompileFletchGeoDataAsync(cts.Token);
        Assert.False(offlineHot);
        Assert.Equal(2, offlineRes.GeositeCategories);
        Assert.True(FileUtils.IsValidFletchGeoFile(ctrl.Core.FletchGeoDataPath));

        // 2. Delete fletch.fgd so StartCoreAsync auto-compiles it before launching Fletch into fgd-mmap
        FileUtils.TryDelete(ctrl.Core.FletchGeoDataPath);
        await ctrl.StartCoreAsync(cts.Token);
        try
        {
            Assert.True(FileUtils.IsValidFletchGeoFile(ctrl.Core.FletchGeoDataPath));
            var status = await ctrl.GetRuntimeStatusAsync(ct: cts.Token);
            Assert.True(status.Running);
            Assert.Equal(AppConstants.CoreTypeFletch, status.CoreType);
            Assert.Equal("fgd-mmap", status.GeodataBackend);
            Assert.Equal(2, status.FgdGeositeCategories);
            Assert.Equal(2, status.FgdGeoipCategories);

            // 3. Update geosite.dat and call CompileFletchGeoDataAsync while running -> HotReloaded = true
            WriteSyntheticGeoSiteDat(geositePath, ["cn", "google", "github"]);
            var (hotRes, hotReloaded) = await ctrl.CompileFletchGeoDataAsync(cts.Token);
            Assert.True(hotReloaded);
            Assert.Equal(3, hotRes.GeositeCategories);

            var statusAfter = await ctrl.GetRuntimeStatusAsync(ct: cts.Token);
            Assert.Equal("fgd-mmap", statusAfter.GeodataBackend);
            Assert.Equal(3, statusAfter.FgdGeositeCategories);
        }
        finally
        {
            await ctrl.StopCoreAsync(ct: CancellationToken.None);
        }
    }

    [Fact]
    public async Task BundledFletchFgdOnly_StagesWithoutMihomoGeoFiles_And_SatisfiesFletchConfigBuild()
    {
        var fletchSrc = ResolveBuiltFletchBinary();
        Assert.True(fletchSrc != null && File.Exists(fletchSrc),
            "Built fletch.exe not found; expected in bin/fletch/fletch.exe");

        // 1. Compile a synthetic fletch.fgd into a clean temporary source dir, then copy ONLY fletch.exe + fletch.fgd into bundledBin
        var compileScratch = Path.Combine(_tempDir, "fgd-src");
        Directory.CreateDirectory(compileScratch);
        WriteSyntheticGeoIpDat(Path.Combine(compileScratch, "geoip.dat"), ["CN", "US"]);
        WriteSyntheticGeoSiteDat(Path.Combine(compileScratch, "geosite.dat"), ["cn", "google", "category-ads-all"]);

        var bundledBin = Path.Combine(_tempDir, "slim-bin");
        var bundledFletchDir = Path.Combine(bundledBin, "fletch");
        Directory.CreateDirectory(bundledFletchDir);
        var bundledFletchExe = Path.Combine(bundledFletchDir, AppConstants.FletchBinaryName);
        var bundledFgd = Path.Combine(bundledFletchDir, AppConstants.FletchGeoDataFileName);
        File.Copy(fletchSrc!, bundledFletchExe, overwrite: true);

        var compileStore = new AppStore(Path.Combine(_tempDir, "compiler-store"));
        using (var compilerCore = new CoreManager(compileStore, bundledBinDirectory: bundledBin))
        {
            var compiled = await compilerCore.CompileFletchGeoDataOfflineAsync(compileScratch, bundledFgd);
            Assert.Equal(3, compiled.GeositeCategories);
            Assert.Equal(2, compiled.GeoipCategories);
        }
        Assert.True(FileUtils.IsValidFletchGeoFile(bundledFgd));

        // 2. Boot a fresh user profile with ONLY slim-bin/fletch/{fletch.exe,fletch.fgd} (no mihomo.exe, no .dat/.mmdb)
        var userDataDir = Path.Combine(_tempDir, "slim-user");
        var store = new AppStore(userDataDir);
        store.UpdateSettings(s =>
        {
            s.CoreType = AppConstants.CoreTypeFletch;
            s.BlockQuic = true;
            s.UseBuiltinRules = true;
        });

        using var core = new CoreManager(store, bundledBinDirectory: bundledBin);
        Assert.Null(core.ResolveBinaryPathForCore(AppConstants.CoreTypeMihomo));
        Assert.Equal(bundledFletchExe, core.ResolveBinaryPathForCore(AppConstants.CoreTypeFletch));

        // Fletch sees GeoData ready from pre-bundled fletch.fgd; Mihomo still accurately reports missing .dat/.mmdb
        Assert.True(core.EnsureAndCheckGeoData());
        Assert.True(FileUtils.IsValidFletchGeoFile(core.FletchGeoDataPath));
        Assert.False(core.HasValidDatGeoFiles());
        Assert.False(core.HasMihomoRequiredGeoData());
        Assert.False(core.EnsureAndCheckGeoData(AppConstants.CoreTypeMihomo));
        Assert.False(core.IsFletchGeoDataStaleOrMissing());

        // Inventory places fletch.fgd first for Fletch with compiled status & category counts
        var inv = core.GetGeoDataInventory();
        Assert.NotEmpty(inv);
        Assert.Equal(AppConstants.FletchGeoDataFileName, inv[0].Name);
        Assert.Equal("compiled", inv[0].Status);
        Assert.Equal(3, inv[0].GeositeCategories);
        Assert.Equal(2, inv[0].GeoipCategories);

        // Verify DartController.BuildCurrentConfigInternalAsync keeps GEOSITE/GEOIP & BlockQuic rules when only slim bundled fletch.fgd exists
        using var ctrl = new DartController(
            customDataDir: Path.Combine(_tempDir, "slim-ctrl"),
            bundledBinDirectory: bundledBin);
        ctrl.Store.UpdateSettings(s =>
        {
            s.CoreType = AppConstants.CoreTypeFletch;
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
        Assert.False(ctrl.Core.HasValidDatGeoFiles());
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
        store.UpdateSettings(s => s.CoreType = AppConstants.CoreTypeFletch);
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

        static async Task RunBuildRawAsync(string exe, string dlc, string csv, string gdir, string asnCsv, string outFgd, CancellationToken ct)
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

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await RunBuildRawAsync(fletchBin, dlcDir, v4Csv, geoipDir, asnV4Csv, core.FletchGeoDataPath, cts.Token);
        Assert.True(FileUtils.TryReadFletchGeoHeader(core.FletchGeoDataPath, out var hdrGs, out var hdrGi, out _, out var hdrHasAsn));
        Assert.Equal(3, hdrGs);
        Assert.Equal(3, hdrGi);
        Assert.True(hdrHasAsn);

        var inspect1 = await core.InspectFletchGeoDataAsync(ct: cts.Token);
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
            s.CoreType = AppConstants.CoreTypeFletch;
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
    }

    private static void WriteSyntheticGeoIpDat(string path, IReadOnlyList<string> countryCodes)
    {
        using var ms = new MemoryStream();
        for (var idx = 0; idx < countryCodes.Count; idx++)
        {
            using var entry = new MemoryStream();
            WritePbString(entry, 1, countryCodes[idx]);
            // Emit 80 distinct /24 IPv4 CIDRs per country so even 2 countries comfortably exceed 1024 bytes
            for (var n = 0; n < 80; n++)
            {
                using var cidr = new MemoryStream();
                WritePbBytes(cidr, 1, [(byte)(11 + idx), (byte)(n + 1), 0, 0]);
                WritePbVarint(cidr, 2, 24);
                WritePbBytes(entry, 2, cidr.ToArray());
            }
            WritePbBytes(ms, 1, entry.ToArray());
        }
        File.WriteAllBytes(path, ms.ToArray());
    }

    private static void WriteSyntheticGeoSiteDat(string path, IReadOnlyList<string> categories)
    {
        using var ms = new MemoryStream();
        for (var idx = 0; idx < categories.Count; idx++)
        {
            using var entry = new MemoryStream();
            WritePbString(entry, 1, categories[idx]);
            // Emit 30 distinct domain suffixes per category so file size comfortably exceeds 1024 bytes
            for (var n = 0; n < 30; n++)
            {
                using var dom = new MemoryStream();
                WritePbVarint(dom, 1, 2); // Domain suffix
                WritePbString(dom, 2, $"svc{n}.{categories[idx].Replace('-', '_')}.example.com");
                WritePbBytes(entry, 2, dom.ToArray());
            }
            WritePbBytes(ms, 1, entry.ToArray());
        }
        File.WriteAllBytes(path, ms.ToArray());
    }

    private static void WritePbVarint(Stream s, int fieldNum, ulong val)
    {
        WriteRawVarint(s, (ulong)((fieldNum << 3) | 0));
        WriteRawVarint(s, val);
    }

    private static void WritePbString(Stream s, int fieldNum, string text) =>
        WritePbBytes(s, fieldNum, Encoding.UTF8.GetBytes(text));

    private static void WritePbBytes(Stream s, int fieldNum, byte[] data)
    {
        WriteRawVarint(s, (ulong)((fieldNum << 3) | 2));
        WriteRawVarint(s, (ulong)data.Length);
        s.Write(data, 0, data.Length);
    }

    private static void WriteRawVarint(Stream s, ulong v)
    {
        while (v >= 0x80)
        {
            s.WriteByte((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }
        s.WriteByte((byte)v);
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
                        var c2u = s.CopyToAsync(up, ct);
                        var u2c = up.CopyToAsync(s, ct);
                        await Task.WhenAny(c2u, u2c).ConfigureAwait(false);
                        try { await s.FlushAsync(ct).ConfigureAwait(false); } catch { }
                        await Task.WhenAny(c2u, Task.Delay(200, ct)).ConfigureAwait(false);
                    }
                }, ct);
            }
        }
        catch { }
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
            s.CoreType = AppConstants.CoreTypeFletch;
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
        Assert.Equal(Path.Combine(fakeBundled, "fletch", AppConstants.FletchBinaryName), cleanMgr.ResolveBinaryPathForCore(AppConstants.CoreTypeFletch));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
