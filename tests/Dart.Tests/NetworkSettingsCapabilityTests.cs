using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Xunit;

namespace Dart.Tests;

public sealed class NetworkSettingsCapabilityTests
{
    private static HydratedSubscription CreateSampleProfile() => new()
    {
        Id = "cap-test",
        Name = "Capability Test",
        Format = "links",
        Nodes =
        [
            new ProxyNode
            {
                Name = "HK-01",
                Type = "ss",
                Server = "hk.example.com",
                Port = 8388,
                Cipher = "aes-256-gcm",
                Password = "secret"
            }
        ]
    };

    [Fact]
    public void FletchInfoResponse_DeserializesCapabilities_AndDefaultsMissingToFalse()
    {
        var modernJson = """
            {
              "name": "fletch",
              "version": "1.2.3",
              "tunStrictRoute": true,
              "tunAutoDetectInterface": true,
              "proxyIpVersion": true
            }
            """;
        var modern = JsonSerializer.Deserialize(modernJson, DartJsonContext.Default.FletchInfoResponse);
        Assert.NotNull(modern);
        Assert.True(modern.TunStrictRoute);
        Assert.True(modern.TunAutoDetectInterface);
        Assert.True(modern.ProxyIpVersion);
        Assert.Equal(FletchCapabilities.AllSupported, FletchCapabilities.FromInfo(modern));

        var legacyJson = """
            {
              "name": "fletch",
              "version": "1.0.0",
              "mrs": true,
              "fgd": true
            }
            """;
        var legacy = JsonSerializer.Deserialize(legacyJson, DartJsonContext.Default.FletchInfoResponse);
        Assert.NotNull(legacy);
        Assert.False(legacy.TunStrictRoute);
        Assert.False(legacy.TunAutoDetectInterface);
        Assert.False(legacy.ProxyIpVersion);
        Assert.Equal(FletchCapabilities.None, FletchCapabilities.FromInfo(legacy));
        Assert.Equal(FletchCapabilities.None, FletchCapabilities.FromInfo(null));
    }

    [Fact]
    public void CoreConfigBuilder_OmitsUnsupportedNetworkSettings_AndEmitsWhenSupported()
    {
        var profile = CreateSampleProfile();
        var settings = new AppSettings
        {
            EnableTun = true,
            TunStrictRoute = false,
            TunAutoDetectInterface = false,
            EnableIpv6 = true,
            DnsStrategy = "ipv4_only"
        };

        var unsupported = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = settings,
            SupportsTunStrictRoute = false,
            SupportsTunAutoDetectInterface = false,
            SupportsProxyIpVersion = false
        });
        Assert.DoesNotContain("strict-route:", unsupported.Yaml);
        Assert.DoesNotContain("auto-detect-interface:", unsupported.Yaml);
        Assert.DoesNotContain("ip-version:", unsupported.Yaml);
        Assert.Contains("ipv6: true", unsupported.Yaml);

        var supported = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = settings,
            SupportsTunStrictRoute = true,
            SupportsTunAutoDetectInterface = true,
            SupportsProxyIpVersion = true
        });
        Assert.Contains("strict-route: false", supported.Yaml);
        Assert.Contains("auto-detect-interface: false", supported.Yaml);
        Assert.Contains("ip-version: ipv4", supported.Yaml);
        Assert.Contains("ipv6: false", supported.Yaml);
    }

    [Fact]
    public void TopologyAndFingerprint_IgnoreUnsupportedCapabilities_AndHotReloadIpVersionWhenSupported()
    {
        var sBase = new AppSettings
        {
            EnableTun = true,
            TunStrictRoute = true,
            TunAutoDetectInterface = true,
            EnableIpv6 = true,
            DnsStrategy = "prefer_ipv4"
        };
        var sChanged = sBase.Clone();
        sChanged.TunStrictRoute = false;
        sChanged.TunAutoDetectInterface = false;
        sChanged.DnsStrategy = "ipv4_only";

        // Older Fletch binary (no capabilities): topology and fingerprint stay identical (zero no-op restarts).
        Assert.Equal(
            RunningCoreTopology.Capture(sBase, FletchCapabilities.None),
            RunningCoreTopology.Capture(sChanged, FletchCapabilities.None));

        var snapBaseNone = ConfigInputSnapshot.Create(
            "p1", "h1", null, 1, 1, null, sBase, AppConstants.AutoGroup, null, capabilities: FletchCapabilities.None);
        var snapChangedNone = ConfigInputSnapshot.Create(
            "p1", "h1", null, 1, 1, null, sChanged, AppConstants.AutoGroup, null, capabilities: FletchCapabilities.None);
        Assert.Equal(snapBaseNone.Fingerprint, snapChangedNone.Fingerprint);

        // Supported Fletch binary: toggling strict-route or auto-detect-interface changes topology & fingerprint.
        var sStrictOff = sBase.Clone();
        sStrictOff.TunStrictRoute = false;
        Assert.NotEqual(
            RunningCoreTopology.Capture(sBase, FletchCapabilities.AllSupported),
            RunningCoreTopology.Capture(sStrictOff, FletchCapabilities.AllSupported));

        var sAutoDetectOff = sBase.Clone();
        sAutoDetectOff.TunAutoDetectInterface = false;
        Assert.NotEqual(
            RunningCoreTopology.Capture(sBase, FletchCapabilities.AllSupported),
            RunningCoreTopology.Capture(sAutoDetectOff, FletchCapabilities.AllSupported));

        // Supported Fletch binary: changing only ip-version (prefer_ipv4 -> prefer_ipv6 / ipv6_only)
        // updates fingerprint for apply while keeping RunningCoreTopology identical so hot reload is used.
        var sPreferV6 = sBase.Clone();
        sPreferV6.DnsStrategy = "prefer_ipv6";
        var sV6Only = sBase.Clone();
        sV6Only.DnsStrategy = "ipv6_only";

        var topoBase = RunningCoreTopology.Capture(sBase, FletchCapabilities.AllSupported);
        Assert.Equal(topoBase, RunningCoreTopology.Capture(sPreferV6, FletchCapabilities.AllSupported));
        Assert.Equal(topoBase, RunningCoreTopology.Capture(sV6Only, FletchCapabilities.AllSupported));

        var snapBaseAll = ConfigInputSnapshot.Create(
            "p1", "h1", null, 1, 1, null, sBase, AppConstants.AutoGroup, null, capabilities: FletchCapabilities.AllSupported);
        var snapPreferV6All = ConfigInputSnapshot.Create(
            "p1", "h1", null, 1, 1, null, sPreferV6, AppConstants.AutoGroup, null, capabilities: FletchCapabilities.AllSupported);
        Assert.NotEqual(snapBaseAll.Fingerprint, snapPreferV6All.Fingerprint);
    }

    [Fact]
    public void MainConfigValidation_RejectsGvisorAndMixed_AcceptsSmoltcpAndSystem()
    {
        var exGvisor = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ValidateAndApplyMainConfigToSettings("tun:\n  stack: gvisor\n", new AppSettings(), true));
        Assert.Contains("gvisor", exGvisor.Message, StringComparison.OrdinalIgnoreCase);

        var exMixed = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ValidateAndApplyMainConfigToSettings("tun:\n  stack: mixed\n", new AppSettings(), true));
        Assert.Contains("mixed", exMixed.Message, StringComparison.OrdinalIgnoreCase);

        var sSmoltcp = new AppSettings { TunStack = "system" };
        CoreConfigBuilder.ValidateAndApplyMainConfigToSettings("tun:\n  stack: smoltcp\n", sSmoltcp, true);
        Assert.Equal("smoltcp", sSmoltcp.TunStack);

        var sSystem = new AppSettings { TunStack = "smoltcp" };
        CoreConfigBuilder.ValidateAndApplyMainConfigToSettings("tun:\n  stack: system\n", sSystem, true);
        Assert.Equal("system", sSystem.TunStack);
    }
}
