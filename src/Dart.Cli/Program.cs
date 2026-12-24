using System.Globalization;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;

namespace Dart.Cli;

internal static class Program {
    public static async Task<int> Main(string[] args) {
        try {
            var utf8 = new UTF8Encoding(false);
            Console.InputEncoding = utf8;
            Console.OutputEncoding = utf8;
        } catch { }

        if (args.Length == 0 || HasFlag(args, "-h", "--help") || EqI(args[0], "help")) {
            PrintUsage();
            return 0;
        }
        if (HasFlag(args, "-v", "--version") || EqI(args[0], "version")) {
            Console.WriteLine($"dartctl {DartCliBuildInfo.Version}");
            return 0;
        }

        var customDataDir = ReadOption(args, "--data-dir");
        var rpcTimeoutMs = ReadIntOption(args, "--timeout-ms");
        var jsonMode = HasFlag(args, "--json");
        var dryRun = HasFlag(args, "--dry-run");
        var pos = ExtractPositionals(args);
        if (pos.Count == 0) {
            PrintUsage();
            return 0;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var cmd = pos[0].ToLowerInvariant();
        if (cmd == "mcp") {
            return await McpStdioServer.RunAsync(
                Console.OpenStandardInput(),
                Console.OpenStandardOutput(),
                (rpcReq, ct) => ControlPipeClient.SendAsync(rpcReq, customDataDir, 2000, rpcTimeoutMs, ct),
                DartCliBuildInfo.Version,
                cts.Token).ConfigureAwait(false);
        }

        var rpc = BuildCliRequest(cmd, pos, args, dryRun, out var usageErr);
        if (rpc == null) {
            Console.Error.WriteLine(usageErr ?? "Invalid command. Run 'dartctl --help' for usage.");
            return 2;
        }

        var resp = await ControlPipeClient.SendAsync(rpc, customDataDir, 2000, rpcTimeoutMs, cts.Token).ConfigureAwait(false);
        if (jsonMode) {
            Console.WriteLine(JsonSerializer.Serialize(resp, CliJsonContext.Default.ControlRpcResponse));
            return resp.Ok ? 0 : 1;
        }
        if (!resp.Ok) {
            Console.Error.WriteLine($"Error [{resp.ErrorCode ?? "error"}]: {resp.Error}");
            return 1;
        }
        PrintHumanResult(resp.Data);
        return 0;
    }

    private static ControlRpcRequest? BuildCliRequest(
        string cmd, List<string> pos, string[] args, bool dryRun, out string? error) {
        error = null;
        var p = new ControlRpcParams {
            Query = ReadOption(args, "--query") ?? ReadOption(args, "-q"),
            Region = ReadOption(args, "--region") ?? ReadOption(args, "-r"),
            Limit = ReadIntOption(args, "--limit") ?? ReadIntOption(args, "-n"),
            Group = ReadOption(args, "--group") ?? ReadOption(args, "-g"),
            Network = ReadOption(args, "--network"),
            ProcessName = ReadOption(args, "--process"),
            Port = ReadIntOption(args, "--port"),
            ResolveDns = HasFlag(args, "--no-dns") ? false : null,
            DryRun = dryRun ? true : null
        };
        ControlRpcRequest Req(string m) => new() { Id = "cli-1", Method = m, Params = p };
        switch (cmd) {
            case "ping": return Req("ping");
            case "status": return Req("get_status");
            case "groups": return Req("list_groups");
            case "diag": return Req("diagnose_network");
            case "smart": return Req("get_smart_telemetry");
            case "logs": return Req("list_logs");
            case "node" when pos.Count >= 2: {
                var sub = pos[1].ToLowerInvariant();
                if (sub is "list" or "ls") return Req("list_nodes");
                if (sub == "unpin") { p.Pin = false; return Req("select_node"); }
                if (sub == "test") { p.Node = ReadOption(args, "--node") ?? (pos.Count >= 3 ? pos[2] : null); return Req("test_nodes"); }
                if (sub == "select") {
                    if (pos.Count < 3) { error = "Usage: dartctl node select <node-or-group> [--group <g>] [--pin] [--dry-run]"; return null; }
                    p.Node = pos[2];
                    if (HasFlag(args, "--pin")) p.Pin = true;
                    return Req("select_node");
                }
                error = $"Unknown node subcommand '{pos[1]}'.";
                return null;
            }
            case "mode":
                if (pos.Count < 2) { error = "Usage: dartctl mode <rule|global|direct|block> [--dry-run]"; return null; }
                p.Mode = pos[1];
                return Req("switch_mode");
            case "proxy":
                if (pos.Count < 2 || ParseOnOff(pos[1]) is not { } pOn) { error = "Usage: dartctl proxy <on|off> [--dry-run]"; return null; }
                p.Enable = pOn;
                return Req("set_system_proxy");
            case "tun":
                if (pos.Count < 2 || ParseOnOff(pos[1]) is not { } tOn) { error = "Usage: dartctl tun <on|off> [--dry-run]"; return null; }
                p.Enable = tOn;
                return Req("toggle_tun");
            case "route": {
                var target = pos.Count >= 3 && EqI(pos[1], "explain") ? pos[2] : pos.Count >= 2 ? pos[1] : null;
                if (string.IsNullOrWhiteSpace(target)) {
                    error = "Usage: dartctl route explain <host-or-ip[:port]> [--network tcp|udp] [--process <exe>] [--no-dns]";
                    return null;
                }
                p.Target = target;
                return Req("route_explain");
            }
            case "rule" when pos.Count >= 2: {
                var sub = pos[1].ToLowerInvariant();
                if (sub is "list" or "ls") return Req("list_rules");
                if (sub == "add") {
                    if (pos.Count < 5) { error = "Usage: dartctl rule add <type> <value> <outbound> [--dry-run]"; return null; }
                    (p.Action, p.RuleType, p.Value, p.Outbound) = ("add", pos[2], pos[3], pos[4]);
                    return Req("manage_rule");
                }
                if (sub is "remove" or "rm" or "del") {
                    if (pos.Count < 3) { error = "Usage: dartctl rule remove <rule-id> [--dry-run]"; return null; }
                    (p.Action, p.RuleId) = ("remove", pos[2]);
                    return Req("manage_rule");
                }
                error = $"Unknown rule subcommand '{pos[1]}'.";
                return null;
            }
            case "conn": return Req("list_connections");
            case "dns" when pos.Count >= 2: {
                var sub = pos[1].ToLowerInvariant();
                if (sub == "records") return Req("list_dns_records");
                if (sub == "check") {
                    if (pos.Count < 3) { error = "Usage: dartctl dns check <domain>"; return null; }
                    p.Target = pos[2];
                    return Req("dns_check");
                }
                error = $"Unknown dns subcommand '{pos[1]}'.";
                return null;
            }
            case "flush":
                p.Action = pos.Count >= 2 ? pos[1] : "dns";
                return Req("flush_runtime");
            default:
                error = $"Unknown command '{cmd}'. Run 'dartctl --help' for usage.";
                return null;
        }
    }

    private static void PrintHumanResult(ControlRpcResultData? d) {
        if (d == null) return;
        if (d.Message != null) { Console.WriteLine(d.Message); return; }
        if (d.Status is { } st) {
            Console.WriteLine($"Dart {st.AppVersion} | Core: {(st.Running ? $"Running (Fletch {st.CoreVersion ?? "?"})" : "Stopped")}");
            Console.WriteLine($"Mode: {st.ClashMode} | System Proxy: {(st.SystemProxyOn ? "ON" : "OFF")} | TUN: {(st.TunOn ? "ON" : "OFF")}");
            Console.WriteLine($"Profile: {st.ActiveProfileName ?? "-"} | Selected: {st.Selected} -> {st.ResolvedNode ?? "-"}");
            Console.WriteLine(
                $"Nodes: {st.ReachableNodes}/{st.TotalNodes} reachable | Conns: {st.ActiveConnections} | Control: {st.ControlMode}");
            return;
        }
        if (d.Route is { } r) {
            Console.WriteLine($"Target      : {r.Host}{(r.Port.HasValue ? $":{r.Port}" : "")} ({r.Network})");
            Console.WriteLine($"Source      : {r.Source} ({r.Confidence})");
            Console.WriteLine($"Matched Rule: {r.MatchedRuleText}");
            Console.WriteLine($"Chain       : {string.Join(" -> ", r.Chain)}");
            Console.WriteLine($"Outbound    : {r.FinalOutbound}");
            if (r.ResolvedIps.Count > 0) Console.WriteLine($"Resolved IP : {string.Join(", ", r.ResolvedIps)}");
            if (!r.DnsSkipped) Console.WriteLine($"DNS Path    : {r.DnsResolver} ({r.DnsDetour})");
            if (r.SmartScore.HasValue || !string.IsNullOrEmpty(r.SmartReason)) {
                var sc = r.SmartScore?.ToString() ?? "-";
                var rtt = r.SmartEwmaRttMs?.ToString("0.0") ?? "-";
                Console.WriteLine($"Smart v2    : score={sc} ({r.SmartQualityLevel ?? "-"}) rtt={rtt}ms reason={r.SmartReason ?? "-"}");
            }
            return;
        }
        if (d.NodeList is { } nl) {
            Console.WriteLine($"Selected: {nl.Selected} | Showing {nl.Nodes.Count}/{nl.TotalCount} node(s)");
            foreach (var n in nl.Nodes) {
                var delay = n.DelayMs is > 0 ? $"{n.DelayMs}ms" : "-";
                var score = n.SmartScore.HasValue ? $" score:{n.SmartScore}" : "";
                Console.WriteLine($"  [{n.Region,-2}] {n.Name} ({n.Protocol}) {delay}{score}");
            }
            return;
        }
        if (d.Groups is { } grps) {
            foreach (var g in grps) Console.WriteLine($"  {g.Name} ({g.Type}, {g.OverrideMode}) -> {g.CurrentOutbound}");
            return;
        }
        if (d.Mutation is { } m) {
            Console.WriteLine($"{(m.DryRun ? "[DRY-RUN] " : "")}{m.Summary}");
            return;
        }
        if (d.Diagnostics is { } diag) {
            Console.WriteLine($"Diagnostics: {diag.PassCount} pass, {diag.WarnCount} warn, {diag.FailCount} fail");
            foreach (var c in diag.Checks) Console.WriteLine($"  [{c.Status.ToUpperInvariant(),-4}] {c.Id}: {c.Detail}");
            return;
        }
        if (d.DnsCompare is { } dc) {
            Console.WriteLine($"DNS Compare ({dc.Host}): {dc.AssessmentStatus} ({dc.AssessmentResult})");
            foreach (var p in dc.Probes)
                Console.WriteLine($"  [{p.Status,-4}] {p.Id} ({p.Via}): {(p.Answers.Count > 0 ? string.Join(", ", p.Answers) : p.Error ?? "-")}");
            return;
        }
        if (d.Smart is { } sm) {
            Console.WriteLine($"Smart v2 ({sm.Mode}): {sm.Summary}");
            foreach (var b in sm.Buckets) Console.WriteLine($"  bucket {b.Bucket} ({b.Network}) -> {b.Selected}");
            return;
        }
        if (d.TrafficContext is { } tc) {
            foreach (var c in tc.Connections) {
                var ep = string.IsNullOrEmpty(c.Host) ? c.DestinationIp : c.Host;
                Console.WriteLine($"  [{c.Network}] {ep}:{c.DestinationPort} ({c.ProcessName}) -> {c.Outbound} [{c.Rule}]");
            }
            foreach (var dr in tc.DnsRecords)
                Console.WriteLine($"  {dr.Time} {dr.Domain} ({dr.Qtype}/{dr.Source}) -> {string.Join(", ", dr.Answers)}");
            foreach (var l in tc.Logs) Console.WriteLine($"  {l.Time} [{l.Level}] {l.Message}");
            return;
        }
        if (d.Rules is { } rl) {
            Console.WriteLine($"Active rules: {rl.ActiveRuleCount} | Local rules: {rl.LocalRules.Count}");
            foreach (var lr in rl.LocalRules) Console.WriteLine($"  {lr.Id}: {lr.Type},{lr.Value},{lr.Target} ({(lr.Enabled ? "on" : "off")})");
            return;
        }
        if (d.DelayTest is { } dt) {
            Console.WriteLine($"Tested {dt.TestedCount} node(s), {dt.ReachableCount} reachable:");
            foreach (var (k, v) in dt.Delays) Console.WriteLine($"  {k}: {(v is > 0 ? $"{v}ms" : "timeout")}");
        }
    }

    private static bool EqI(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool? ParseOnOff(string s) => s.Trim().ToLowerInvariant() switch {
        "on" or "true" or "1" or "enable" => true, "off" or "false" or "0" or "disable" => false, _ => null
    };
    private static bool HasFlag(string[] args, params string[] flags) =>
        args.Any(a => flags.Any(f => EqI(a, f)));
    private static string? ReadOption(string[] args, string flag) {
        for (var i = 0; i < args.Length - 1; i++) if (EqI(args[i], flag)) return args[i + 1];
        return null;
    }
    private static int? ReadIntOption(string[] args, string flag) =>
        ReadOption(args, flag) is { } s && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
    private static List<string> ExtractPositionals(string[] args) {
        HashSet<string> withVal = new(StringComparer.OrdinalIgnoreCase) {
            "--data-dir", "--timeout-ms", "--query", "-q", "--region", "-r", "--limit", "-n", "--group", "-g",
            "--network", "--process", "--port", "--node"
        };
        List<string> list = [];
        for (var i = 0; i < args.Length; i++) {
            if (withVal.Contains(args[i])) { i++; continue; }
            if (args[i].StartsWith('-')) continue;
            list.Add(args[i]);
        }
        return list;
    }

    private static void PrintUsage() => Console.WriteLine("""
        dartctl - Dart Network Control CLI & MCP Server

        Usage:
          dartctl mcp [--data-dir <dir>] [--timeout-ms <ms>]
          dartctl status [--json]
          dartctl route explain <host[:port]> [--network tcp|udp] [--process <exe>] [--no-dns] [--json]
          dartctl node list [--region <code>] [--query <q>] [--limit <n>] [--json]
          dartctl node select <node-or-group> [--group <g>] [--pin] [--dry-run] [--json]
          dartctl node unpin [--dry-run] [--json]
          dartctl node test [--node <name> | --region <code>] [--limit <n>] [--json]
          dartctl groups [--json]
          dartctl mode <rule|global|direct|block> [--dry-run] [--json]
          dartctl proxy <on|off> [--dry-run] [--json]
          dartctl tun <on|off> [--dry-run] [--json]
          dartctl rule list [--query <q>] [--json]
          dartctl rule add <type> <value> <outbound> [--dry-run] [--json]
          dartctl rule remove <rule-id> [--dry-run] [--json]
          dartctl conn list [--query <q>] [--limit <n>] [--json]
          dartctl dns check <domain> [--json]
          dartctl dns records [--query <q>] [--limit <n>] [--json]
          dartctl diag [--json]
          dartctl smart [--limit <n>] [--json]
          dartctl logs [--query <q>] [--limit <n>] [--json]
          dartctl flush [dns|fakeip|connections|all] [--query <q>] [--dry-run] [--json]
        """);
}
