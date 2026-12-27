using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Xunit;

namespace Dart.Tests;

public sealed class GeodataStatusTests
{
    [Fact]
    public void EvaluateGeodataBackendCheck_FgdMmapAndMem_ReturnPass()
    {
        var mmapInfo = new FletchInfoResponse
        {
            GeodataBackend = "fgd-mmap",
            FgdGeositeCategories = 120,
            FgdGeoipCategories = 250
        };
        var (status1, detail1) = ToolboxService.EvaluateGeodataBackendCheck(true, mmapInfo, "/nonexistent/fletch.fgd");
        Assert.Equal("pass", status1);
        Assert.Contains("Fast Rule Index", detail1, StringComparison.Ordinal);
        Assert.Contains("120 GeoSite / 250 GeoIP", detail1, StringComparison.Ordinal);

        var memInfo = new FletchInfoResponse
        {
            GeodataBackend = "fgd-mem",
            FgdGeositeCategories = 10,
            FgdGeoipCategories = 20
        };
        var (status2, detail2) = ToolboxService.EvaluateGeodataBackendCheck(true, memInfo, "/nonexistent/fletch.fgd");
        Assert.Equal("pass", status2);
        Assert.Contains("Fast Rule Index", detail2, StringComparison.Ordinal);
    }

    [Fact]
    public void EvaluateGeodataBackendCheck_NoneOrEmpty_ReturnsFailWithRecoveryCopy()
    {
        var noneInfo = new FletchInfoResponse
        {
            GeodataBackend = "none"
        };
        var (status1, detail1) = ToolboxService.EvaluateGeodataBackendCheck(true, noneInfo, "/nonexistent/fletch.fgd");
        Assert.Equal("fail", status1);
        Assert.Contains("geodata missing", detail1, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("update fletch.fgd", detail1, StringComparison.OrdinalIgnoreCase);

        var degradedInfo = new FletchInfoResponse
        {
            GeodataBackend = "none",
            GeodataDegraded = true,
            GeodataDegradedRules = 3,
            GeodataDegradedDnsPolicies = 2
        };
        var (status2, detail2) = ToolboxService.EvaluateGeodataBackendCheck(true, degradedInfo, "/nonexistent/fletch.fgd");
        Assert.Equal("fail", status2);
        Assert.Contains("3 rules", detail2, StringComparison.Ordinal);
        Assert.Contains("2 DNS filters", detail2, StringComparison.Ordinal);
        Assert.Contains("update fletch.fgd", detail2, StringComparison.OrdinalIgnoreCase);

        var nullBackend = new FletchInfoResponse { GeodataBackend = null };
        var (status3, _) = ToolboxService.EvaluateGeodataBackendCheck(true, nullBackend, "/nonexistent/fletch.fgd");
        Assert.Equal("fail", status3);
    }

    [Theory]
    [InlineData("dat-lazy")]
    [InlineData("mmdb")]
    public void EvaluateGeodataBackendCheck_LegacyBackends_ReturnWarnStandardMode(string backend)
    {
        var legacyInfo = new FletchInfoResponse
        {
            GeodataBackend = backend
        };
        var (status, detail) = ToolboxService.EvaluateGeodataBackendCheck(true, legacyInfo, "/nonexistent/fletch.fgd");
        Assert.Equal("warn", status);
        Assert.Contains(backend, detail, StringComparison.Ordinal);
        Assert.Contains("standard mode", detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fast rule index", detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EvaluateGeodataBackendCheck_StoppedMissingFile_ReturnsWarn()
    {
        var (status, detail) = ToolboxService.EvaluateGeodataBackendCheck(false, null, "/nonexistent/fletch.fgd");
        Assert.Equal("warn", status);
        Assert.Equal("fletch.fgd missing", detail);
    }

    [Fact]
    public void FletchInfoResponse_DeserializesLegacyAndAdditiveDiagnosticFields()
    {
        const string legacyJson = """
            {
              "engine": "fletch",
              "version": "0.22.2",
              "smart": true,
              "mrs": true,
              "fgd": true,
              "geodataBackend": "none",
              "fgdGeositeCategories": 0,
              "fgdGeoipCategories": 0,
              "fgdHasAsn": false,
              "fgdAsnRanges": 0
            }
            """;
        var legacy = JsonSerializer.Deserialize(legacyJson, DartJsonContext.Default.FletchInfoResponse);
        Assert.NotNull(legacy);
        Assert.Equal("none", legacy!.GeodataBackend);
        Assert.False(legacy.GeodataDegraded);
        Assert.Equal(0, legacy.GeodataDegradedRules);
        Assert.Equal(0, legacy.GeodataDegradedDnsPolicies);
        Assert.Null(legacy.GeodataDependencies);

        const string extendedJson = """
            {
              "engine": "fletch",
              "version": "0.22.2",
              "smart": true,
              "mrs": true,
              "fgd": true,
              "geodataBackend": "none",
              "fgdGeositeCategories": 0,
              "fgdGeoipCategories": 0,
              "fgdHasAsn": false,
              "fgdAsnRanges": 0,
              "geodataDegraded": true,
              "geodataDegradedRules": 4,
              "geodataDegradedDnsPolicies": 3,
              "geodataDependencies": {
                "geositeRules": 2,
                "geoipRules": 1,
                "asnRules": 1,
                "dnsNameserverPolicyGeosite": 1,
                "dnsFallbackFilterGeoip": true,
                "dnsFakeIpFilterGeosite": 1
              }
            }
            """;
        var extended = JsonSerializer.Deserialize(extendedJson, DartJsonContext.Default.FletchInfoResponse);
        Assert.NotNull(extended);
        Assert.True(extended!.GeodataDegraded);
        Assert.Equal(4, extended.GeodataDegradedRules);
        Assert.Equal(3, extended.GeodataDegradedDnsPolicies);
        Assert.NotNull(extended.GeodataDependencies);
        Assert.Equal(2, extended.GeodataDependencies!.GeositeRules);
        Assert.Equal(1, extended.GeodataDependencies.GeoipRules);
        Assert.Equal(1, extended.GeodataDependencies.AsnRules);
        Assert.Equal(1, extended.GeodataDependencies.DnsNameserverPolicyGeosite);
        Assert.True(extended.GeodataDependencies.DnsFallbackFilterGeoip);
        Assert.Equal(1, extended.GeodataDependencies.DnsFakeIpFilterGeosite);
    }
}
