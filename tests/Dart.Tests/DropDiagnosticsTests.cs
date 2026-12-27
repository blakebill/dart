using System.Net;
using System.Net.Sockets;
using System.Text;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Xunit;

namespace Dart.Tests;

public sealed class DropDiagnosticsTests : IDisposable
{
    private readonly string _tempDir;

    public DropDiagnosticsTests()
    {
        _tempDir = Path.Combine(AppContext.BaseDirectory, "test-drop-diag-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void ShareLinkParser_CapturesUnsupportedSchemesAndMalformedEntries()
    {
        var validVless = "vless://11111111-2222-3333-4444-555555555555@jp.example.com:443?security=tls&sni=jp.example.com#JP%20Valid";
        var ssrLink = "ssr://YWJjZGVmZ2g=#Legacy%20SSR";
        var hysteriaLink = "hysteria://hy.example.com:443?auth=secret#Old%20Hysteria";
        var wireguardLink = "wireguard://privkey@wg.example.com:51820#WG%20Node";
        var badVmess = "vmess://!!!not-valid-base64!!!";
        var missingPbkVless = "vless://11111111-2222-3333-4444-555555555555@us.example.com:443?security=reality&sni=www.microsoft.com#No%20PBK";
        var missingHaloPass = "halo://edge.example.com:443#No%20Halo%20Pass";
        var badPortTrojan = "trojan://secret@sg.example.com:0#Bad%20Port";

        var combined = string.Join('\n',
        [
            validVless,
            ssrLink,
            hysteriaLink,
            wireguardLink,
            badVmess,
            missingPbkVless,
            missingHaloPass,
            badPortTrojan
        ]);
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(combined));

        var parsed = SubscriptionService.ParseContent(payload);

        Assert.Equal("links", parsed.Format);
        Assert.Single(parsed.Nodes);
        Assert.Equal("JP Valid", parsed.Nodes[0].Name);

        Assert.True(parsed.Diagnostics.HasDrops);
        Assert.Equal(7, parsed.Diagnostics.SkippedCount);
        Assert.Equal(7, parsed.Diagnostics.Samples.Count);

        Assert.Equal(1, parsed.Diagnostics.ReasonCounts["unsupported-scheme:ssr"]);
        Assert.Equal(1, parsed.Diagnostics.ReasonCounts["unsupported-scheme:hysteria"]);
        Assert.Equal(1, parsed.Diagnostics.ReasonCounts["unsupported-scheme:wireguard"]);
        Assert.Equal(1, parsed.Diagnostics.ReasonCounts["invalid-base64"]);
        Assert.Equal(1, parsed.Diagnostics.ReasonCounts["missing-reality-pbk"]);
        Assert.Equal(1, parsed.Diagnostics.ReasonCounts["missing-halo-password"]);
        Assert.Equal(1, parsed.Diagnostics.ReasonCounts["invalid-port"]);

        Assert.Equal(2, parsed.Diagnostics.Samples[0].Index);
        Assert.Equal("Legacy SSR", parsed.Diagnostics.Samples[0].Label);
        Assert.Equal("unsupported-scheme:ssr", parsed.Diagnostics.Samples[0].ReasonCode);

        var summaryEn = parsed.Diagnostics.FormatReasonSummary(isEn: true);
        var summaryZh = parsed.Diagnostics.FormatReasonSummary(isEn: false);
        Assert.False(string.IsNullOrWhiteSpace(summaryEn));
        Assert.False(string.IsNullOrWhiteSpace(summaryZh));
    }

    [Fact]
    public void ShareLinkParser_CapsSamplesAt25WhilePreservingTotalSkippedCount()
    {
        var lines = new List<string>
        {
            "vless://11111111-2222-3333-4444-555555555555@jp.example.com:443?security=tls#JP%20Valid"
        };
        for (var i = 1; i <= 40; i++)
        {
            lines.Add($"ssr://YWJjZGVmZ2g=#SSR%20{i:D2}");
        }

        var parsed = SubscriptionService.ParseContent(string.Join('\n', lines));

        Assert.Single(parsed.Nodes);
        Assert.True(parsed.Diagnostics.HasDrops);
        Assert.Equal(40, parsed.Diagnostics.SkippedCount);
        Assert.Equal(40, parsed.Diagnostics.ReasonCounts["unsupported-scheme:ssr"]);
        Assert.Equal(NodeDropDiagnostics.DefaultMaxSamples, parsed.Diagnostics.Samples.Count);
        Assert.Equal("SSR 01", parsed.Diagnostics.Samples[0].Label);
        Assert.Equal("SSR 25", parsed.Diagnostics.Samples[^1].Label);
    }

    [Fact]
    public void ClashYamlParser_CapturesMissingTypeServerAndInvalidPort()
    {
        var yaml = """
            proxies:
              - name: HK Valid
                type: ss
                server: hk.example.com
                port: 8388
                cipher: aes-256-gcm
                password: secret
              - name: Missing Type
                server: no-type.example.com
                port: 443
              - name: Missing Server
                type: trojan
                port: 443
                password: secret
              - name: Bad Port
                type: trojan
                server: bad-port.example.com
                port: 70000
                password: secret
              - not-a-mapping-entry
            """;

        var parsed = SubscriptionService.ParseContent(yaml);

        Assert.Equal("clash", parsed.Format);
        Assert.Single(parsed.Nodes);
        Assert.Equal("HK Valid", parsed.Nodes[0].Name);

        Assert.True(parsed.Diagnostics.HasDrops);
        Assert.Equal(4, parsed.Diagnostics.SkippedCount);
        Assert.Equal(1, parsed.Diagnostics.ReasonCounts["missing-type"]);
        Assert.Equal(1, parsed.Diagnostics.ReasonCounts["missing-server"]);
        Assert.Equal(1, parsed.Diagnostics.ReasonCounts["invalid-port"]);
        Assert.Equal(1, parsed.Diagnostics.ReasonCounts["invalid-entry"]);
        Assert.Equal(4, parsed.Diagnostics.Samples.Count);
        Assert.Equal(2, parsed.Diagnostics.Samples[0].Index);
        Assert.Equal("Missing Type", parsed.Diagnostics.Samples[0].Label);
    }

    [Fact]
    public void CustomNodeBatchParser_CapturesSkippedLinksAlongsideValidNodes()
    {
        var input = string.Join('\n',
        [
            "trojan://pass123@sg.example.com:443?sni=sg.example.com#SG%20Trojan",
            "wireguard://priv@wg.example.com:51820#WG%20Skip",
            "halo://edge.example.com:443#Halo%20NoPass"
        ]);

        var (nodes, diagnostics) = ShareLinkParser.ParseCustomNodeBatchInputWithDiagnostics(input);

        Assert.Single(nodes);
        Assert.Equal("SG Trojan", nodes[0].Name);
        Assert.True(diagnostics.HasDrops);
        Assert.Equal(2, diagnostics.SkippedCount);
        Assert.Equal(1, diagnostics.ReasonCounts["unsupported-scheme:wireguard"]);
        Assert.Equal(1, diagnostics.ReasonCounts["missing-halo-password"]);
    }

    [Fact]
    public async Task ZeroValidNodes_ReturnsDiagnosticsInParserAndThrowsOnImportAndRawSave()
    {
        var onlyUnsupported = string.Join('\n',
        [
            "ssr://YWJjZGVmZ2g=#Legacy%20SSR",
            "wireguard://privkey@wg.example.com:51820#WG%20Node"
        ]);

        var parsed = SubscriptionService.ParseContent(onlyUnsupported);
        Assert.Empty(parsed.Nodes);
        Assert.Equal("unknown", parsed.Format);
        Assert.Equal(2, parsed.Diagnostics.SkippedCount);

        using var controller = new DartController(Path.Combine(_tempDir, "zero-valid-store"));
        using var server = StartSingleResponseLoopbackServer(() => onlyUnsupported);
        await Assert.ThrowsAnyAsync<Exception>(() => controller.AddSubscriptionAsync("Empty Profile", server.Url));
    }

    [Fact]
    public void CoreConfigBuilder_PopulatesDropDiagnosticsForIncompatibleNodes()
    {
        var profile = new HydratedSubscription
        {
            Id = "compat-diag-test",
            Name = "Compat Diag",
            Format = "clash",
            Nodes =
            [
                new ProxyNode
                {
                    Name = "HK Valid",
                    Type = "ss",
                    Server = "hk.example.com",
                    Port = 8388,
                    Cipher = "aes-256-gcm",
                    Password = "secret"
                },
                new ProxyNode
                {
                    Name = "Legacy SSR",
                    Type = "ssr",
                    Server = "ssr.example.com",
                    Port = 8388
                },
                new ProxyNode
                {
                    Name = "Broken Relay",
                    Type = "ss",
                    Server = "relay.example.com",
                    Port = 8388,
                    Cipher = "aes-256-gcm",
                    Password = "secret",
                    DialerProxy = "NonExistentUpstream"
                }
            ]
        };

        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = new AppSettings(),
            HasGeoData = false
        });

        Assert.Equal(2, built.DroppedNodes);
        Assert.Equal(2, built.IncompatibleNodes);
        Assert.NotNull(built.DropDiagnostics);
        Assert.True(built.DropDiagnostics!.HasDrops);
        Assert.Equal(2, built.DropDiagnostics.SkippedCount);
        Assert.Equal(1, built.DropDiagnostics.ReasonCounts["protocol:ssr"]);
        Assert.Equal(1, built.DropDiagnostics.ReasonCounts["dialer-proxy-invalid"]);
        Assert.Equal(2, built.DropDiagnostics.Samples.Count);
    }

    [Fact]
    public async Task DartController_TracksClearsAndExposesDropDiagnosticsEndToEnd()
    {
        using var controller = new DartController(Path.Combine(_tempDir, "controller-store"));

        var batchResult = await controller.ImportCustomNodesWithDiagnosticsAsync(string.Join('\n',
        [
            "trojan://pass123@sg.example.com:443?sni=sg.example.com#SG%20Custom",
            "ssr://YWJjZGVmZ2g=#Dropped%20SSR"
        ]));

        Assert.Single(batchResult.Imported);
        Assert.True(batchResult.Diagnostics.HasDrops);
        Assert.Equal(1, batchResult.Diagnostics.SkippedCount);
        Assert.NotNull(controller.LastCustomImportDiagnostics);
        Assert.Equal(1, controller.LastCustomImportDiagnostics!.SkippedCount);

        var dirtyYaml = """
            proxies:
              - name: HK Valid
                type: ss
                server: hk.example.com
                port: 8388
                cipher: aes-256-gcm
                password: secret
              - name: Missing Server Node
                type: trojan
                port: 443
                password: secret
              - name: Legacy SSR Node
                type: ssr
                server: ssr.example.com
                port: 8388
            """;

        var cleanYaml = """
            proxies:
              - name: HK Valid
                type: ss
                server: hk.example.com
                port: 8388
                cipher: aes-256-gcm
                password: secret
            """;

        var servedBody = dirtyYaml;
        using var server = StartSingleResponseLoopbackServer(() => servedBody);

        var added = await controller.AddSubscriptionAsync("Diag Test Profile", server.Url);
        Assert.NotNull(added.LastDropDiagnostics);
        Assert.True(added.LastDropDiagnostics!.HasDrops);
        Assert.Equal(1, added.LastDropDiagnostics.SkippedCount);
        Assert.Equal(1, added.LastDropDiagnostics.ReasonCounts["missing-server"]);

        var tracked = controller.GetProfileDropDiagnostics(added.Id);
        Assert.NotNull(tracked);
        Assert.Equal(1, tracked!.SkippedCount);

        var activation = await controller.ActivateSubscriptionWithResultAsync(added.Id);
        Assert.Equal(added.Id, activation.ProfileId);
        Assert.True(activation.HasDrops);
        Assert.Equal(1, activation.DroppedNodes);
        Assert.Equal(1, activation.IncompatibleNodes);
        Assert.Contains("protocol:ssr", activation.IncompatibleReasons);
        Assert.NotNull(activation.DropDiagnostics);
        Assert.Equal(1, activation.DropDiagnostics!.SkippedCount);

        var savedDirty = await controller.SaveRawSubscriptionContentAsync(added.Id, dirtyYaml);
        Assert.NotNull(savedDirty.LastDropDiagnostics);
        Assert.Equal(1, savedDirty.LastDropDiagnostics!.SkippedCount);
        Assert.NotNull(controller.GetProfileDropDiagnostics(added.Id));

        var savedClean = await controller.SaveRawSubscriptionContentAsync(added.Id, cleanYaml);
        Assert.Null(savedClean.LastDropDiagnostics);
        Assert.Null(controller.GetProfileDropDiagnostics(added.Id));

        servedBody = cleanYaml;
        var refreshed = await controller.RefreshSubscriptionAsync(added.Id);
        Assert.Null(refreshed.DropDiagnostics);
        Assert.Null(controller.GetProfileDropDiagnostics(added.Id));
    }

    private static LoopbackHttpServer StartSingleResponseLoopbackServer(Func<string> bodyFactory)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cts = new CancellationTokenSource();
        var task = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cts.Token);
                }
                catch
                {
                    break;
                }

                using (client)
                await using (var stream = client.GetStream())
                {
                    var buffer = new byte[4096];
                    _ = await stream.ReadAsync(buffer, cts.Token);
                    var body = Encoding.UTF8.GetBytes(bodyFactory());
                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, cts.Token);
                    await stream.WriteAsync(body, cts.Token);
                    await stream.FlushAsync(cts.Token);
                }
            }
        });
        return new LoopbackHttpServer(listener, cts, task, $"http://127.0.0.1:{port}/sub");
    }

    private sealed class LoopbackHttpServer(TcpListener listener, CancellationTokenSource cts, Task loopTask, string url) : IDisposable
    {
        public string Url { get; } = url;

        public void Dispose()
        {
            try { cts.Cancel(); } catch { }
            try { listener.Stop(); } catch { }
            try { loopTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
            cts.Dispose();
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }
}
