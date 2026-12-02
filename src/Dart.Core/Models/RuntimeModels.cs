using System.Text.Json.Serialization;

namespace Dart.Core.Models;

public sealed class CoreRuntimeStatus
{
    public bool Running { get; set; }
    public bool SystemProxyOn { get; set; }
    public bool TunOn { get; set; }
    public bool CoreInstalled { get; set; }
    public string CoreType { get; set; } = AppConstants.CoreTypeFletch;
    public string? CoreVersion { get; set; }
    public string? CoreBinaryPath { get; set; }
    public bool KernelSmart { get; set; }
    public bool KernelSmartMode { get; set; }
    public string? GeodataBackend { get; set; }
    public int FgdGeositeCategories { get; set; }
    public int FgdGeoipCategories { get; set; }
    public string ClashMode { get; set; } = "rule";
    public string? Selected { get; set; }
    public string? ResolvedNode { get; set; }
    public string? AutoNow { get; set; }
    public string? SmartNow { get; set; }
    public string? FallbackNow { get; set; }
    public string? ActiveProfileId { get; set; }
    public string? ActiveProfileName { get; set; }
    public ManagedNodeOverride? NodeOverride { get; set; }
    public bool IsAdmin { get; set; }
}

public readonly record struct TrafficSample(long Up, long Down, long TotalUp = 0, long TotalDown = 0);

public sealed class LogEntry
{
    public long Sequence { get; set; }
    public DateTimeOffset Timestamp { get; set; }
    public string Level { get; set; } = "info";
    public string Line { get; set; } = "";
}

public sealed class ConnectionMetadata
{
    private string _destinationPort = "";
    private string _sourcePort = "";

    public string Host { get; set; } = "";

    [JsonPropertyName("destinationIP")]
    public string DestinationIp { get; set; } = "";

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string DestinationPort
    {
        get => _destinationPort;
        set => _destinationPort = value ?? "";
    }

    [JsonPropertyName("sourceIP")]
    public string SourceIp { get; set; } = "";

    [JsonConverter(typeof(Dart.Core.Serialization.FlexibleStringConverter))]
    public string SourcePort
    {
        get => _sourcePort;
        set => _sourcePort = value ?? "";
    }
    public string Type { get; set; } = "";
    public string Network { get; set; } = "tcp";
    public string Process { get; set; } = "";
    public string ProcessPath { get; set; } = "";
}

public sealed class ConnectionItem
{
    public string Id { get; set; } = "";
    public string Start { get; set; } = "";
    public long Upload { get; set; }
    public long Download { get; set; }
    public string Rule { get; set; } = "";
    public string RulePayload { get; set; } = "";
    public List<string> Chains { get; set; } = [];
    public ConnectionMetadata Metadata { get; set; } = new();

    [JsonIgnore]
    public long UploadRate { get; set; }

    [JsonIgnore]
    public long DownloadRate { get; set; }

    [JsonIgnore]
    public long ClosedAtUnixMs { get; set; }
}

public sealed class ConnectionsResponse
{
    public long UploadTotal { get; set; }
    public long DownloadTotal { get; set; }
    public List<ConnectionItem>? Connections { get; set; }
}

public sealed class ConnectionSnapshotView
{
    public long Sequence { get; set; }
    public int TotalConnections { get; set; }
    public long Up { get; set; }
    public long Down { get; set; }
    public long TotalUpRate { get; set; }
    public long TotalDownRate { get; set; }
    public List<ConnectionItem> Rows { get; set; } = [];
    public List<ConnectionItem> ClosedRows { get; set; } = [];
}

public sealed class ConnectionGroupStat
{
    public string Key { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int ConnectionCount { get; set; }
    public int ActiveCount { get; set; }
    public long Download { get; set; }
    public long Upload { get; set; }
    public long DownloadRate { get; set; }
    public long UploadRate { get; set; }
    public double TrafficShare { get; set; }
}

public sealed class ClashProxyState
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Now { get; set; }
    public List<string>? All { get; set; }
}

public sealed class ClashDelayResponse
{
    public int Delay { get; set; }
    public string? Message { get; set; }
}

public sealed class ClashConfigsResponse
{
    public string? Mode { get; set; }
    [JsonPropertyName("log-level")]
    public string? LogLevel { get; set; }
    public ClashTunState? Tun { get; set; }
}

public sealed class ClashTunState
{
    public bool Enable { get; set; }
}

public sealed class ClashRuleItem
{
    public string Type { get; set; } = "";
    public string Payload { get; set; } = "";
    public string Proxy { get; set; } = "";
}

public sealed class ClashRulesResponse
{
    public List<ClashRuleItem>? Rules { get; set; }
}

public sealed class ClashVersionResponse
{
    public string? Version { get; set; }
}

public sealed class FletchLogEnvelope
{
    public long Ts { get; set; }
    public string? Level { get; set; }
    public string? Component { get; set; }
    public string? Event { get; set; }
    public string? Msg { get; set; }
}

public sealed class FletchInfoResponse
{
    public string? Engine { get; set; }
    public string? Version { get; set; }
    public bool Smart { get; set; }
    public List<string>? SmartModes { get; set; }
    public bool Tun { get; set; }
    public bool TunActive { get; set; }
    public int TunMtu { get; set; }
    public string? TunStack { get; set; }
    public bool Mrs { get; set; }
    public bool Fgd { get; set; }
    public string? GeodataBackend { get; set; }
    public int FgdGeositeCategories { get; set; }
    public int FgdGeoipCategories { get; set; }
    public bool FgdHasAsn { get; set; }
    public long FgdAsnRanges { get; set; }
}

public sealed class DnsRecordItem
{
    public long Id { get; set; }
    public string Time { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Qtype { get; set; } = "";
    public string Source { get; set; } = "";
    public List<string> Answers { get; set; } = [];
    public string Upstream { get; set; } = "";
    public long LatencyMs { get; set; }
    public bool Cached { get; set; }

    public static string ClassifySource(string? rawSource) =>
        (rawSource ?? "").Trim().ToLowerInvariant() switch
        {
            "fake-ip" or "fakeip" or "suppressed" => "fake-ip",
            "cache" => "cache",
            "hosts" => "hosts",
            "error" => "error",
            _ => "upstream"
        };

    public static bool MatchesFilter(DnsRecordItem r, string query, string srcFilter, string qtypeFilter)
    {
        var src = ClassifySource(r.Source);
        if (!string.IsNullOrEmpty(srcFilter) && src != srcFilter)
            return false;

        if (!string.IsNullOrEmpty(qtypeFilter) && !string.Equals(r.Qtype, qtypeFilter, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrEmpty(query))
        {
            var hay = $"{r.Domain}\n{r.Qtype}\n{r.Source}\n{r.Upstream}\n{string.Join(' ', r.Answers)}";
            if (!hay.Contains(query, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}

public sealed class DnsRecordsSnapshot
{
    [JsonIgnore]
    public bool Supported { get; set; } = true;
    public bool FakeIpEnabled { get; set; }
    public int CacheCount { get; set; }
    public int FakeIpCount { get; set; }
    public long TotalQueries { get; set; }
    public long CacheHits { get; set; }
    public long FakeIpHits { get; set; }
    public long ErrorCount { get; set; }
    public List<DnsRecordItem> Records { get; set; } = [];
}

public sealed class FletchGeodataCompileResult
{
    [JsonPropertyName("output_path")]
    public string OutputPath { get; set; } = "";

    [JsonPropertyName("file_size")]
    public long FileSize { get; set; }

    [JsonPropertyName("geosite_categories")]
    public int GeositeCategories { get; set; }

    [JsonPropertyName("geoip_categories")]
    public int GeoipCategories { get; set; }

    [JsonPropertyName("total_domain_rules")]
    public long TotalDomainRules { get; set; }

    [JsonPropertyName("total_ip_ranges")]
    public long TotalIpRanges { get; set; }

    [JsonPropertyName("asn_ranges")]
    public long AsnRanges { get; set; }

    [JsonPropertyName("compile_ms")]
    public long CompileMs { get; set; }
}

public sealed class FletchGeodataInspectResult
{
    [JsonPropertyName("file_size")]
    public long FileSize { get; set; }

    [JsonPropertyName("is_mmap")]
    public bool IsMmap { get; set; }

    [JsonPropertyName("crc32_ok")]
    public bool Crc32Ok { get; set; }

    [JsonPropertyName("build_unix_sec")]
    public long BuildUnixSec { get; set; }

    [JsonPropertyName("geosite_categories")]
    public int GeositeCategories { get; set; }

    [JsonPropertyName("geoip_categories")]
    public int GeoipCategories { get; set; }

    [JsonPropertyName("has_asn")]
    public bool HasAsn { get; set; }

    [JsonPropertyName("asn_ranges")]
    public long AsnRanges { get; set; }
}

public sealed class DialFeedbackEvent
{
    public long Sequence { get; set; }
    public string Group { get; set; } = "";
    public string Proxy { get; set; } = "";
    public string Phase { get; set; } = "tcp";
    public bool Success { get; set; }
    public string? ErrorClass { get; set; }
    public double? DurationMs { get; set; }
    public long Timestamp { get; set; }
}

public sealed class DialFeedbackResponse
{
    public long Sequence { get; set; }
    public string? Instance { get; set; }
    public List<DialFeedbackEvent>? Events { get; set; }
}

public sealed class NodeRegionSummary
{
    public string Code { get; set; } = "ZZ";
    public string Label { get; set; } = "";
    public int Count { get; set; }
}

public sealed class SmartNodeQuality
{
    public string Level { get; set; } = "unknown";
    public int? DisplayDelay { get; set; }
    public double? Ewma { get; set; }
    public double FailureRate { get; set; }
}

public sealed class PolicyGroupViewItem
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "select";
    public string OverrideMode { get; set; } = "source";
    public bool Selectable { get; set; }
    public string CurrentOutbound { get; set; } = "";
    public List<string> Choices { get; set; } = [];
}

public sealed class GeoDataFileInfo
{
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public long? UpdatedAt { get; set; }
    public string Status { get; set; } = "missing";
    public int GeositeCategories { get; set; }
    public int GeoipCategories { get; set; }
    public bool HasAsn { get; set; }
}

public sealed class UwpAppItem
{
    public string Sid { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Moniker { get; set; }
    public string? PackageFullName { get; set; }
    public bool IsSystem { get; set; }
    public bool Exempt { get; set; }
}

public sealed class RunningAppItem
{
    public string Name { get; set; } = "";
    public string Executable { get; set; } = "";
}

public sealed class RouteInspectResult
{
    public string Input { get; set; } = "";
    public string Host { get; set; } = "";
    public int? Port { get; set; }
    public int? IpVersion { get; set; }
    public List<string> Addresses { get; set; } = [];
    public string? DnsError { get; set; }
    public string Source { get; set; } = "generated";
    public string MatchedType { get; set; } = "MATCH";
    public string MatchedPayload { get; set; } = "";
    public string Policy { get; set; } = "";
    public List<string> Chain { get; set; } = [];
    public string FinalOutbound { get; set; } = "";
    public string DnsResolver { get; set; } = "";
    public string DnsDetour { get; set; } = "";
    public bool DnsSkipped { get; set; }
    public string Confidence { get; set; } = "exact";
    public List<string> UnresolvedRules { get; set; } = [];
}

public sealed class PortInspectItem
{
    public int Port { get; set; }
    public string Role { get; set; } = "custom";
    public bool Listening { get; set; }
    public bool Expected { get; set; }
    public bool Ours { get; set; }
    public bool Conflict { get; set; }
    public int? OwnerPid { get; set; }
    public string? OwnerName { get; set; }
    public long DurationMs { get; set; }
    public string Status { get; set; } = "pass";
}

public sealed class DnsProbeItem
{
    public string Id { get; set; } = "";
    public string Address { get; set; } = "";
    public string Via { get; set; } = "direct";
    public string Status { get; set; } = "pass";
    public List<string> Answers { get; set; } = [];
    public long DurationMs { get; set; }
    public string? Error { get; set; }
}

public sealed class DnsCompareResult
{
    public string Host { get; set; } = "";
    public List<DnsProbeItem> Results { get; set; } = [];
    public string AssessmentStatus { get; set; } = "pass";
    public string AssessmentResult { get; set; } = "no-anomaly";
    public List<string> AssessmentValues { get; set; } = [];
}

public sealed class NetworkDiagCheck
{
    public string Id { get; set; } = "";
    public string Status { get; set; } = "pass";
    public string Detail { get; set; } = "";
    public long DurationMs { get; set; }
}

public sealed class NetworkDiagResult
{
    public string GeneratedAt { get; set; } = "";
    public string CoreType { get; set; } = AppConstants.CoreTypeFletch;
    public List<NetworkDiagCheck> Checks { get; set; } = [];
    public int PassCount { get; set; }
    public int WarnCount { get; set; }
    public int FailCount { get; set; }
    public int SkipCount { get; set; }
}

public sealed class ConfigCheckResult
{
    public string CoreType { get; set; } = AppConstants.CoreTypeFletch;
    public string SourceName { get; set; } = "";
    public string SourceFormat { get; set; } = "";
    public int SourceNodes { get; set; }
    public int SourceRules { get; set; }
    public string SourcePreview { get; set; } = "";
    public bool SourceTruncated { get; set; }
    public bool Installed { get; set; }
    public string ValidationStatus { get; set; } = "pass";
    public string ValidationMessage { get; set; } = "";
    public int? ErrorLine { get; set; }
    public int? ErrorColumn { get; set; }
    public int GeneratedNodes { get; set; }
    public int DroppedNodes { get; set; }
    public int IncompatibleNodes { get; set; }
    public List<string> IncompatibleReasons { get; set; } = [];
    public int GeneratedRules { get; set; }
    public bool TunEnabled { get; set; }
    public string DnsMode { get; set; } = "";
    public int Bytes { get; set; }
    public int Lines { get; set; }
    public string GeneratedPreview { get; set; } = "";
    public bool GeneratedTruncated { get; set; }
}

public sealed class UpdateCheckInfo
{
    public bool HasUpdate { get; set; }
    public string CurrentVersion { get; set; } = AppConstants.AppVersion;
    public string? LatestVersion { get; set; }
    public string? DownloadUrl { get; set; }
    public string? Sha256 { get; set; }
    public long? AssetSize { get; set; }
    public string? ReleasePageUrl { get; set; }
}

public sealed class GitHubReleaseDto
{
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("assets")]
    public List<GitHubAssetDto>? Assets { get; set; }
}

public sealed class GitHubAssetDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("digest")]
    public string? Digest { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string? BrowserDownloadUrl { get; set; }
}

public sealed class IpifyResponseDto
{
    [JsonPropertyName("ip")]
    public string? Ip { get; set; }
}
