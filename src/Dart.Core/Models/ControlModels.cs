using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Dart.Core.Models;

public static class ControlConstants {
    public const string ModeOff = "off";
    public const string ModeReadOnly = "readonly";
    public const string ModeReadWrite = "readwrite";
    public const string DefaultMode = ModeReadOnly;
    public const string CliBinaryName = "dartctl.exe";
    public const int MaxPipeFrameBytes = 64 * 1024;
    public const int MaxPipeResponseBytes = 4 * 1024 * 1024;

    public static string NormalizeMode(string? raw) => (raw?.Trim().ToLowerInvariant()) switch {
        "off" or "disabled" or "none" => ModeOff,
        "readwrite" or "rw" or "write" or "full" => ModeReadWrite,
        _ => ModeReadOnly
    };

    public static int GetDefaultRpcTimeoutMs(string? method) => (method?.Trim().ToLowerInvariant()) switch {
        "toggle_tun" => 40_000,
        "diagnose_network" or "dns_check" or "test_nodes" or "refresh_subscription" => 35_000,
        "select_node" or "manage_rule" => 20_000,
        "route_explain" => 15_000,
        _ => 10_000
    };

    public static string BuildPipeName(string userSid, string? customDataDir = null) {
        var normSid = (userSid ?? "").Trim().ToUpperInvariant();
        var input = string.IsNullOrWhiteSpace(customDataDir)
            ? normSid
            : $"{normSid}|{Path.GetFullPath(customDataDir).TrimEnd('\\').ToUpperInvariant()}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
        return "dart-control-" + hash[..16];
    }
}

internal sealed class BoundedByteStreamReader(Stream stream, int bufferSize = 4096) {
    private readonly byte[] _buf = new byte[Math.Max(64, bufferSize)];
    private int _pos, _len;

    public async Task<(bool Eof, bool TooLarge, byte[] Line)> ReadLineAsync(
        int maxBytes, CancellationToken ct, bool drainOversized = true) {
        MemoryStream? spill = null;
        var total = 0L;
        var tooLarge = false;
        try {
            while (true) {
                if (_pos >= _len) {
                    _pos = 0;
                    _len = await stream.ReadAsync(_buf.AsMemory(), ct).ConfigureAwait(false);
                    if (_len == 0) {
                        if (tooLarge) return (true, true, []);
                        if (spill == null || spill.Length == 0) return (true, false, []);
                        return (false, false, ExtractLine(spill));
                    }
                }
                var avail = _buf.AsSpan(_pos, _len - _pos);
                var nl = avail.IndexOf((byte)'\n');
                if (nl >= 0) {
                    _pos += nl + 1;
                    if (tooLarge) return (false, true, []);
                    if (spill == null) {
                        if (nl > maxBytes) return (false, true, []);
                        var end = nl > 0 && avail[nl - 1] == (byte)'\r' ? nl - 1 : nl;
                        return (false, false, end > 0 ? avail[..end].ToArray() : []);
                    }
                    if (total + nl > maxBytes) return (false, true, []);
                    if (nl > 0) spill.Write(avail[..nl]);
                    return (false, false, ExtractLine(spill));
                }
                total += avail.Length;
                if (!tooLarge) {
                    if (total > maxBytes) {
                        if (!drainOversized) {
                            _pos = _len;
                            return (false, true, []);
                        }
                        tooLarge = true;
                        spill?.Dispose();
                        spill = null;
                    } else {
                        spill ??= new MemoryStream(Math.Min(maxBytes, Math.Max(256, avail.Length * 2)));
                        spill.Write(avail);
                    }
                } else if (total > (long)maxBytes * 4) {
                    _pos = _len;
                    return (true, true, []);
                }
                _pos = _len;
            }
        } finally {
            spill?.Dispose();
        }
    }

    public async Task<byte[]?> ReadExactAsync(int count, CancellationToken ct) {
        if (count == 0) return [];
        var dst = new byte[count];
        var offset = 0;
        if (_pos < _len) {
            var copy = Math.Min(_len - _pos, count);
            Buffer.BlockCopy(_buf, _pos, dst, 0, copy);
            _pos += copy;
            offset = copy;
        }
        while (offset < count) {
            var n = await stream.ReadAsync(dst.AsMemory(offset, count - offset), ct).ConfigureAwait(false);
            if (n == 0) return null;
            offset += n;
        }
        return dst;
    }

    private static byte[] ExtractLine(MemoryStream ms) {
        if (!ms.TryGetBuffer(out var seg) || seg.Count == 0) return [];
        var len = seg.Count;
        if (seg.Array![seg.Offset + len - 1] == (byte)'\r') len--;
        return len > 0 ? seg.Array.AsSpan(seg.Offset, len).ToArray() : [];
    }
}

public sealed class FletchRouteExplainRequest {
    public string Host { get; set; } = "";
    [JsonPropertyName("dst_ip")] public string? DstIp { get; set; }
    public int? Port { get; set; }
    public string Network { get; set; } = "tcp";
    [JsonPropertyName("process_name")] public string? ProcessName { get; set; }
    [JsonPropertyName("resolve_dns")] public bool ResolveDns { get; set; } = true;
}

public sealed class FletchRouteExplainResponse {
    [JsonPropertyName("matched_rule")] public string? MatchedRule { get; set; }
    [JsonPropertyName("rule_type")] public string? RuleType { get; set; }
    public string? Payload { get; set; }
    public List<string>? Chain { get; set; }
    [JsonPropertyName("final_outbound")] public string? FinalOutbound { get; set; }
    [JsonPropertyName("resolved_ips")] public List<string>? ResolvedIps { get; set; }
    [JsonPropertyName("dns_upstream")] public string? DnsUpstream { get; set; }
    public string? Confidence { get; set; }
}

public sealed class ControlRpcRequest {
    public string Id { get; set; } = "";
    public string Method { get; set; } = "";
    public ControlRpcParams? Params { get; set; }
}

public sealed class ControlRpcParams {
    public string? Target { get; set; }
    public int? Port { get; set; }
    public string? Network { get; set; }
    public string? ProcessName { get; set; }
    public bool? ResolveDns { get; set; }
    public string? Query { get; set; }
    public string? Region { get; set; }
    public int? Limit { get; set; }
    public string? Mode { get; set; }
    public string? Group { get; set; }
    public string? Node { get; set; }
    public bool? Pin { get; set; }
    public bool? Enable { get; set; }
    public string? Action { get; set; }
    public string? RuleType { get; set; }
    public string? Value { get; set; }
    public string? Outbound { get; set; }
    public string? RuleId { get; set; }
    public string? SubscriptionId { get; set; }
    public bool? DryRun { get; set; }
}

public sealed class ControlRpcResponse {
    public string Id { get; set; } = "";
    public bool Ok { get; set; }
    public bool ShuttingDown { get; set; }
    public string? ErrorCode { get; set; }
    public string? Error { get; set; }
    public ControlRpcResultData? Data { get; set; }
}

public sealed class ControlRpcResultData {
    public ControlStatusDto? Status { get; set; }
    public ControlNodeListDto? NodeList { get; set; }
    public List<ControlPolicyGroupDto>? Groups { get; set; }
    public ControlRouteExplainDto? Route { get; set; }
    public ControlNetworkDiagDto? Diagnostics { get; set; }
    public ControlDnsCompareDto? DnsCompare { get; set; }
    public ControlSmartTelemetryDto? Smart { get; set; }
    public ControlTrafficContextDto? TrafficContext { get; set; }
    public ControlRuleListDto? Rules { get; set; }
    public ControlDelayTestDto? DelayTest { get; set; }
    public ControlMutationDto? Mutation { get; set; }
    public string? Message { get; set; }
}

public sealed class ControlStatusDto {
    public string AppVersion { get; set; } = "";
    public string? CoreVersion { get; set; }
    public bool Running { get; set; }
    public string RuntimeState { get; set; } = "stopped";
    public string ClashMode { get; set; } = "rule";
    public bool SystemProxyOn { get; set; }
    public bool TunOn { get; set; }
    public bool TunReadyWithoutUac { get; set; }
    public string? ActiveProfileId { get; set; }
    public string? ActiveProfileName { get; set; }
    public string Selected { get; set; } = "";
    public string? ResolvedNode { get; set; }
    public string? AutoNow { get; set; }
    public string? SmartNow { get; set; }
    public string SmartMode { get; set; } = "balanced";
    public int MixedPort { get; set; }
    public string ControlMode { get; set; } = ControlConstants.DefaultMode;
    public int ReachableNodes { get; set; }
    public int TotalNodes { get; set; }
    public int ActiveConnections { get; set; }
    public long SessionUploadBytes { get; set; }
    public long SessionDownloadBytes { get; set; }
    public string ConsistencyState { get; set; } = "synced";
}

public sealed class ControlNodeItemDto {
    public string Name { get; set; } = "";
    public string Protocol { get; set; } = "";
    public string Region { get; set; } = "";
    public int? DelayMs { get; set; }
    public int? SmartScore { get; set; }
    public string? QualityLevel { get; set; }
    public double? EwmaRttMs { get; set; }
    public bool Alive { get; set; } = true;
    public bool IsCustom { get; set; }
}

public sealed class ControlNodeListDto {
    public string Selected { get; set; } = "";
    public string? SmartNow { get; set; }
    public string? AutoNow { get; set; }
    public string? PinnedNode { get; set; }
    public string? PinnedGroup { get; set; }
    public int TotalCount { get; set; }
    public List<ControlNodeItemDto> Nodes { get; set; } = [];
}

public sealed class ControlPolicyGroupDto {
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string OverrideMode { get; set; } = "source";
    public bool Selectable { get; set; }
    public string CurrentOutbound { get; set; } = "";
    public List<string> Choices { get; set; } = [];
}

public sealed class ControlRouteExplainDto {
    public string Input { get; set; } = "";
    public string Host { get; set; } = "";
    public int? Port { get; set; }
    public string Network { get; set; } = "tcp";
    public string? ProcessName { get; set; }
    public List<string> ResolvedIps { get; set; } = [];
    public bool FakeIpFiltered { get; set; }
    public string? DnsError { get; set; }
    public string Source { get; set; } = "generated";
    public string MatchedType { get; set; } = "MATCH";
    public string MatchedPayload { get; set; } = "";
    public string MatchedRuleText { get; set; } = "";
    public List<string> Chain { get; set; } = [];
    public string FinalOutbound { get; set; } = "";
    public string DnsResolver { get; set; } = "";
    public string DnsDetour { get; set; } = "";
    public bool DnsSkipped { get; set; }
    public string Confidence { get; set; } = "exact";
    public string? SmartMode { get; set; }
    public string? SmartBucket { get; set; }
    public string? SmartReason { get; set; }
    public int? SmartScore { get; set; }
    public string? SmartQualityLevel { get; set; }
    public double? SmartEwmaRttMs { get; set; }
    public double? SmartJitterMs { get; set; }
}

public sealed class ControlDiagCheckDto {
    public string Id { get; set; } = "";
    public string Status { get; set; } = "pass";
    public string Detail { get; set; } = "";
    public long DurationMs { get; set; }
}

public sealed class ControlNetworkDiagDto {
    public string GeneratedAt { get; set; } = "";
    public int PassCount { get; set; }
    public int WarnCount { get; set; }
    public int FailCount { get; set; }
    public List<ControlDiagCheckDto> Checks { get; set; } = [];
}

public sealed class ControlDnsProbeDto {
    public string Id { get; set; } = "";
    public string Address { get; set; } = "";
    public string Via { get; set; } = "direct";
    public string Status { get; set; } = "pass";
    public List<string> Answers { get; set; } = [];
    public long DurationMs { get; set; }
    public string? Error { get; set; }
}

public sealed class ControlDnsCompareDto {
    public string Host { get; set; } = "";
    public string AssessmentStatus { get; set; } = "pass";
    public string AssessmentResult { get; set; } = "no-anomaly";
    public List<ControlDnsProbeDto> Probes { get; set; } = [];
}

public sealed class ControlSmartBucketDto {
    public string Network { get; set; } = "tcp";
    public string Bucket { get; set; } = "";
    public string Selected { get; set; } = "";
    public long TtlRemainingMs { get; set; }
}

public sealed class ControlSmartDecisionDto {
    public long Sequence { get; set; }
    public string Bucket { get; set; } = "";
    public string Selected { get; set; } = "";
    public string? Previous { get; set; }
    public string Reason { get; set; } = "";
    public double? RttMs { get; set; }
}

public sealed class ControlSmartTelemetryDto {
    public string Mode { get; set; } = "balanced";
    public string Preferred { get; set; } = "";
    public string Summary { get; set; } = "";
    public List<ControlSmartBucketDto> Buckets { get; set; } = [];
    public List<ControlSmartDecisionDto> Decisions { get; set; } = [];
}

public sealed class ControlConnectionItemDto {
    public string Id { get; set; } = "";
    public string Network { get; set; } = "";
    public string Host { get; set; } = "";
    public string DestinationIp { get; set; } = "";
    public string DestinationPort { get; set; } = "";
    public string ProcessName { get; set; } = "";
    public string Rule { get; set; } = "";
    public string Outbound { get; set; } = "";
    public List<string> Chain { get; set; } = [];
    public long UploadBytes { get; set; }
    public long DownloadBytes { get; set; }
}

public sealed class ControlDnsRecordDto {
    public string Time { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Qtype { get; set; } = "";
    public string Source { get; set; } = "";
    public List<string> Answers { get; set; } = [];
    public string Upstream { get; set; } = "";
    public long LatencyMs { get; set; }
    public bool Cached { get; set; }
}

public sealed class ControlLogItemDto {
    public string Time { get; set; } = "";
    public string Level { get; set; } = "info";
    public string Source { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class ControlTrafficContextDto {
    public int ActiveConnections { get; set; }
    public long UploadTotal { get; set; }
    public long DownloadTotal { get; set; }
    public long UploadRate { get; set; }
    public long DownloadRate { get; set; }
    public List<ControlConnectionItemDto> Connections { get; set; } = [];
    public List<ControlDnsRecordDto> DnsRecords { get; set; } = [];
    public List<ControlLogItemDto> Logs { get; set; } = [];
}

public sealed class ControlLocalRuleDto {
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string Value { get; set; } = "";
    public string Target { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class ControlRuleListDto {
    public int ActiveRuleCount { get; set; }
    public List<ControlLocalRuleDto> LocalRules { get; set; } = [];
}

public sealed class ControlDelayTestDto {
    public int TestedCount { get; set; }
    public int ReachableCount { get; set; }
    public Dictionary<string, int?> Delays { get; set; } = new(StringComparer.Ordinal);
}

public sealed class ControlMutationDto {
    public bool Applied { get; set; }
    public bool DryRun { get; set; }
    public string Operation { get; set; } = "";
    public string Summary { get; set; } = "";
    public string? Before { get; set; }
    public string? After { get; set; }
    public bool RequiresGuiElevation { get; set; }
}
