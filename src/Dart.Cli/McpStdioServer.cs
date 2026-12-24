using System.Globalization;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;

namespace Dart.Cli;

internal static class McpStdioServer {
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private const int MaxMcpFrameBytes = 1024 * 1024;
    private static readonly McpToolsListResult ToolCatalog = BuildToolCatalog();

    internal const string DefaultProtocolVersion = "2024-11-05";
    internal const string LatestProtocolVersion = "2025-11-25";
    internal static readonly string[] SupportedProtocolVersions = [
        "2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25"
    ];

    internal static string NegotiateProtocolVersion(string? requested) {
        if (string.IsNullOrWhiteSpace(requested)) return DefaultProtocolVersion;
        var req = requested.Trim();
        foreach (var supported in SupportedProtocolVersions) {
            if (string.Equals(supported, req, StringComparison.Ordinal)) return supported;
        }
        return LatestProtocolVersion;
    }

    public static async Task<int> RunAsync(
        Stream stdin, Stream stdout,
        Func<ControlRpcRequest, CancellationToken, Task<ControlRpcResponse>> dispatchAsync,
        string serverVersion, CancellationToken ct = default) {
        var reqSeq = 0;
        var reader = new BoundedByteStreamReader(stdin);
        try {
            while (!ct.IsCancellationRequested) {
                var (eof, tooLarge, useContentLength, payload) = await ReadFrameAsync(reader, ct).ConfigureAwait(false);
                if (tooLarge) {
                    await WriteJsonRpcErrorAsync(
                        stdout, null, -32600, "Invalid Request: frame exceeds 1 MB limit.", useContentLength, ct)
                        .ConfigureAwait(false);
                    if (eof) break;
                    continue;
                }
                if (eof) break;
                if (payload.Length == 0) continue;

                using var doc = TryParseJson(payload);
                if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object) {
                    await WriteJsonRpcErrorAsync(stdout, null, -32700, "Parse error", useContentLength, ct).ConfigureAwait(false);
                    continue;
                }
                var root = doc.RootElement;
                var hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Undefined;
                var method = root.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String
                    ? mEl.GetString() ?? "" : "";

                if (!hasId) {
                    if (method == "notifications/exit") break;
                    continue;
                }

                if (method == "initialize") {
                    string? requested = null;
                    if (root.TryGetProperty("params", out var pEl) && pEl.ValueKind == JsonValueKind.Object
                        && pEl.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String)
                        requested = pv.GetString();
                    var res = new McpInitializeResult {
                        ProtocolVersion = NegotiateProtocolVersion(requested),
                        ServerInfo = new() { Name = "dart-network-control", Version = serverVersion }
                    };
                    await WriteJsonRpcResultAsync(stdout, idEl,
                        JsonSerializer.SerializeToUtf8Bytes(res, CliJsonContext.Compact.McpInitializeResult),
                        useContentLength, ct).ConfigureAwait(false);
                    continue;
                }

                if (method == "ping") {
                    await WriteJsonRpcResultAsync(stdout, idEl, "{}"u8.ToArray(), useContentLength, ct).ConfigureAwait(false);
                    continue;
                }
                if (method is "resources/list" or "resources/templates/list" or "prompts/list") {
                    var emptyCatalog = method switch {
                        "resources/list" => "{\"resources\":[]}"u8.ToArray(),
                        "resources/templates/list" => "{\"resourceTemplates\":[]}"u8.ToArray(),
                        _ => "{\"prompts\":[]}"u8.ToArray()
                    };
                    await WriteJsonRpcResultAsync(stdout, idEl, emptyCatalog, useContentLength, ct).ConfigureAwait(false);
                    continue;
                }

                if (method == "tools/list") {
                    var resBytes = JsonSerializer.SerializeToUtf8Bytes(ToolCatalog, CliJsonContext.Compact.McpToolsListResult);
                    await WriteJsonRpcResultAsync(stdout, idEl, resBytes, useContentLength, ct).ConfigureAwait(false);
                    continue;
                }

                if (method == "tools/call") {
                    if (!root.TryGetProperty("params", out var pEl) || pEl.ValueKind != JsonValueKind.Object
                        || !pEl.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String) {
                        await WriteJsonRpcErrorAsync(stdout, idEl, -32602, "Missing tool name.", useContentLength, ct)
                            .ConfigureAwait(false);
                        continue;
                    }
                    var toolName = nameEl.GetString() ?? "";
                    var argsEl = pEl.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.Object
                        ? aEl : default;
                    var rpcReq = MapToolCallToRpc($"mcp-{++reqSeq}", toolName, argsEl);
                    if (rpcReq == null) {
                        await WriteJsonRpcErrorAsync(stdout, idEl, -32602, $"Unknown tool '{toolName}'.", useContentLength, ct)
                            .ConfigureAwait(false);
                        continue;
                    }
                    var rpcResp = await dispatchAsync(rpcReq, ct).ConfigureAwait(false);
                    var text = FormatToolResultText(rpcResp);
                    var callRes = new McpCallToolResult {
                        Content = [new() { Type = "text", Text = text }],
                        IsError = !rpcResp.Ok
                    };
                    var resBytes = JsonSerializer.SerializeToUtf8Bytes(callRes, CliJsonContext.Compact.McpCallToolResult);
                    await WriteJsonRpcResultAsync(stdout, idEl, resBytes, useContentLength, ct).ConfigureAwait(false);
                    continue;
                }

                await WriteJsonRpcErrorAsync(stdout, idEl, -32601, $"Method not found: {method}", useContentLength, ct)
                    .ConfigureAwait(false);
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        return 0;
    }

    private static string FormatToolResultText(ControlRpcResponse resp) =>
        resp.Ok && resp.Data != null
            ? JsonSerializer.Serialize(resp.Data, CliJsonContext.Default.ControlRpcResultData)
            : JsonSerializer.Serialize(resp, CliJsonContext.Default.ControlRpcResponse);

    private static JsonDocument? TryParseJson(byte[] bytes) {
        try { return JsonDocument.Parse(bytes); } catch { return null; }
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
    private static int? Int(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
        && v.TryGetInt32(out var n) ? n : null;
    private static bool? Bool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v)
        && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    internal static ControlRpcRequest? MapToolCallToRpc(string id, string toolName, JsonElement args) {
        var p = new ControlRpcParams {
            Target = Str(args, "target") ?? Str(args, "host"),
            Port = Int(args, "port"),
            Network = Str(args, "network"),
            ProcessName = Str(args, "process_name") ?? Str(args, "processName"),
            ResolveDns = Bool(args, "resolve_dns") ?? Bool(args, "resolveDns"),
            Query = Str(args, "query") ?? Str(args, "filter"),
            Region = Str(args, "region"),
            Limit = Int(args, "limit"),
            Mode = Str(args, "mode"),
            Group = Str(args, "group"),
            Node = Str(args, "node"),
            Pin = Bool(args, "pin"),
            Enable = Bool(args, "enable"),
            Action = Str(args, "action"),
            RuleType = Str(args, "rule_type") ?? Str(args, "ruleType"),
            Value = Str(args, "value"),
            Outbound = Str(args, "outbound"),
            RuleId = Str(args, "rule_id") ?? Str(args, "ruleId"),
            SubscriptionId = Str(args, "subscription_id") ?? Str(args, "subscriptionId"),
            DryRun = Bool(args, "dry_run") ?? Bool(args, "dryRun")
        };
        var method = toolName.Trim().ToLowerInvariant() switch {
            "dart_get_status" => "get_status",
            "dart_list_nodes" => "list_nodes",
            "dart_list_groups" => "list_groups",
            "dart_route_explain" => "route_explain",
            "dart_diagnose_network" => "diagnose_network",
            "dart_dns_check" => "dns_check",
            "dart_get_smart_telemetry" => "get_smart_telemetry",
            "dart_query_traffic_context" => "query_traffic_context",
            "dart_list_rules" => "list_rules",
            "dart_select_node" => "select_node",
            "dart_switch_mode" => "switch_mode",
            "dart_manage_rule" => "manage_rule",
            "dart_test_nodes" => "test_nodes",
            "dart_flush_runtime" => "flush_runtime",
            "dart_toggle_tun" => "toggle_tun",
            "dart_set_system_proxy" => "set_system_proxy",
            _ => null
        };
        return method == null ? null : new() { Id = id, Method = method, Params = p };
    }

    internal static async Task<(bool Eof, bool TooLarge, bool ContentLengthFramed, byte[] Payload)> ReadFrameAsync(
        BoundedByteStreamReader reader, CancellationToken ct) {
        var (eof, tooLarge, line) = await reader.ReadLineAsync(MaxMcpFrameBytes, ct, drainOversized: true).ConfigureAwait(false);
        if (tooLarge) return (eof, true, false, []);
        if (eof) return (true, false, false, []);
        var trimmed = TrimAscii(line);
        if (trimmed.Length == 0) return (false, false, false, []);
        if (trimmed[0] == (byte)'{') return (false, false, false, trimmed);

        var firstHeader = Encoding.ASCII.GetString(trimmed);
        var colon = firstHeader.IndexOf(':');
        if (colon <= 0) return (false, false, false, trimmed);

        int? contentLen = null;
        void CaptureHeader(string hdrLine) {
            if (hdrLine.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(hdrLine["Content-Length:".Length..].Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var parsedLen)) {
                contentLen = parsedLen;
            }
        }
        CaptureHeader(firstHeader);
        while (true) {
            var (hEof, hTooLarge, hLine) = await reader.ReadLineAsync(8192, ct, drainOversized: false).ConfigureAwait(false);
            if (hTooLarge) return (true, true, true, []);
            if (hEof) return (true, false, true, []);
            var hTrim = TrimAscii(hLine);
            if (hTrim.Length == 0) break;
            CaptureHeader(Encoding.ASCII.GetString(hTrim));
        }
        if (contentLen is not { } cl || cl < 0) return (true, false, true, []);
        if (cl > MaxMcpFrameBytes) return (true, true, true, []);
        var body = await reader.ReadExactAsync(cl, ct).ConfigureAwait(false);
        return body == null ? (true, false, true, []) : (false, false, true, body);
    }

    private static byte[] TrimAscii(byte[] raw) {
        int a = 0, b = raw.Length - 1;
        while (a <= b && raw[a] <= 0x20) a++;
        while (b >= a && raw[b] <= 0x20) b--;
        return a <= b ? raw[a..(b + 1)] : [];
    }

    private static async Task WriteJsonRpcResultAsync(
        Stream stdout, JsonElement idEl, byte[] resultJson, bool contentLengthFramed, CancellationToken ct) {
        using var ms = new MemoryStream(resultJson.Length + 64);
        using (var w = new Utf8JsonWriter(ms)) {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            idEl.WriteTo(w);
            w.WritePropertyName("result");
            w.WriteRawValue(resultJson, skipInputValidation: true);
            w.WriteEndObject();
        }
        await WriteFrameAsync(stdout, ms.ToArray(), contentLengthFramed, ct).ConfigureAwait(false);
    }

    private static async Task WriteJsonRpcErrorAsync(
        Stream stdout, JsonElement? idEl, int code, string message, bool contentLengthFramed, CancellationToken ct) {
        using var ms = new MemoryStream(128);
        using (var w = new Utf8JsonWriter(ms)) {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            if (idEl.HasValue) idEl.Value.WriteTo(w); else w.WriteNullValue();
            w.WriteStartObject("error");
            w.WriteNumber("code", code);
            w.WriteString("message", message);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        await WriteFrameAsync(stdout, ms.ToArray(), contentLengthFramed, ct).ConfigureAwait(false);
    }

    private static async Task WriteFrameAsync(Stream stdout, byte[] body, bool contentLengthFramed, CancellationToken ct) {
        if (contentLengthFramed) {
            var hdr = Utf8NoBom.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            await stdout.WriteAsync(hdr, ct).ConfigureAwait(false);
            await stdout.WriteAsync(body, ct).ConfigureAwait(false);
        } else {
            var framed = new byte[body.Length + 1];
            body.CopyTo(framed, 0);
            framed[^1] = (byte)'\n';
            await stdout.WriteAsync(framed, ct).ConfigureAwait(false);
        }
        await stdout.FlushAsync(ct).ConfigureAwait(false);
    }

    private static McpToolDefinition Tool(string name, string desc, string schemaJson) {
        using var doc = JsonDocument.Parse(schemaJson);
        return new() { Name = name, Description = desc, InputSchema = doc.RootElement.Clone() };
    }

    private static McpToolsListResult BuildToolCatalog() => new() {
        Tools = [
            Tool("dart_get_status",
                "Get Dart runtime status, mode, TUN/system proxy state, selected node, and health summary.",
                """{"type":"object","properties":{},"additionalProperties":false}"""),
            Tool("dart_list_nodes",
                "List proxy nodes (name, protocol, region, latency, Smart v2 score; zero credentials/IPs).",
                """
                {"type":"object","properties":{
                  "region":{"type":"string","description":"Region code or name filter (e.g. HK, JP, US)."},
                  "query":{"type":"string","description":"Name/protocol substring filter."},
                  "limit":{"type":"integer","minimum":1,"maximum":500}
                },"additionalProperties":false}
                """),
            Tool("dart_list_groups",
                "List subscription policy groups, override modes, and selected outbounds.",
                """{"type":"object","properties":{},"additionalProperties":false}"""),
            Tool("dart_route_explain",
                "Explain matched routing rule, policy chain, outbound, DNS resolver, and Smart v2 score.",
                """
                {"type":"object","properties":{
                  "target":{"type":"string","description":"Domain, IP, or host:port to inspect."},
                  "port":{"type":"integer","minimum":1,"maximum":65535},
                  "network":{"type":"string","enum":["tcp","udp"]},
                  "process_name":{"type":"string","description":"Optional process name (e.g. git.exe)."},
                  "resolve_dns":{"type":"boolean","description":"Resolve DNS for IP/GeoIP rules."}
                },"required":["target"],"additionalProperties":false}
                """),
            Tool("dart_diagnose_network",
                "Run Dart connectivity, proxy port, and domestic/overseas egress diagnostics.",
                """{"type":"object","properties":{},"additionalProperties":false}"""),
            Tool("dart_dns_check",
                "Compare direct, local, remote DoH, and proxy DNS answers for a domain.",
                """
                {"type":"object","properties":{
                  "target":{"type":"string","description":"Domain name to probe."}
                },"required":["target"],"additionalProperties":false}
                """),
            Tool("dart_get_smart_telemetry",
                "Inspect Fletch Smart v2 per-domain node bindings, recent decisions, and summary.",
                """
                {"type":"object","properties":{
                  "limit":{"type":"integer","minimum":1,"maximum":64}
                },"additionalProperties":false}
                """),
            Tool("dart_query_traffic_context",
                "Query active connections, recent DNS records, and redacted logs filtered by keyword.",
                """
                {"type":"object","properties":{
                  "query":{"type":"string","description":"Filter by domain, IP, process, or rule."},
                  "limit":{"type":"integer","minimum":1,"maximum":100}
                },"additionalProperties":false}
                """),
            Tool("dart_select_node",
                "Select node/group or pin/unpin Smart/Auto. Requires Read & Routing Control; supports dry_run.",
                """
                {"type":"object","properties":{
                  "node":{"type":"string","description":"Target node or strategy group name."},
                  "group":{"type":"string","description":"Optional policy group name."},
                  "pin":{"type":"boolean","description":"True to force-pin; false without node to unpin."},
                  "dry_run":{"type":"boolean","description":"Preview change without applying."}
                },"additionalProperties":false}
                """),
            Tool("dart_switch_mode",
                "Switch mode (rule/global/direct/block). Requires Read & Routing Control; supports dry_run.",
                """
                {"type":"object","properties":{
                  "mode":{"type":"string","enum":["rule","global","direct","block"]},
                  "dry_run":{"type":"boolean"}
                },"required":["mode"],"additionalProperties":false}
                """),
            Tool("dart_manage_rule",
                "List, add, or remove local routing rules (Proxy/DIRECT/REJECT/policy group). Supports dry_run.",
                """
                {"type":"object","properties":{
                  "action":{"type":"string","enum":["list","add","remove"]},
                  "query":{"type":"string","description":"Optional filter for list."},
                  "limit":{"type":"integer","minimum":1,"maximum":500,"description":"Max items for list."},
                  "rule_type":{"type":"string","enum":["DOMAIN","DOMAIN-SUFFIX","DOMAIN-KEYWORD",
                    "IP-CIDR","IP-CIDR6","PROCESS-NAME","DST-PORT"]},
                  "value":{"type":"string","description":"Domain, CIDR, process name, or port."},
                  "outbound":{"type":"string","description":"Proxy, DIRECT, REJECT, or policy group."},
                  "rule_id":{"type":"string","description":"Local rule ID for remove."},
                  "dry_run":{"type":"boolean"}
                },"required":["action"],"additionalProperties":false}
                """),
            Tool("dart_test_nodes",
                "Probe latency for a node, region, or up to 20 nodes. Requires Read & Routing Control.",
                """
                {"type":"object","properties":{
                  "node":{"type":"string"},
                  "region":{"type":"string"},
                  "limit":{"type":"integer","minimum":1,"maximum":20}
                },"additionalProperties":false}
                """),
            Tool("dart_flush_runtime",
                "Flush Fletch DNS cache, Fake-IP pool, or close active/matching connections. Supports dry_run.",
                """
                {"type":"object","properties":{
                  "action":{"type":"string","enum":["dns","fakeip","connections","all"]},
                  "query":{"type":"string","description":"Host/IP/process filter for closing connections."},
                  "dry_run":{"type":"boolean"}
                },"required":["action"],"additionalProperties":false}
                """)
        ]
    };
}
