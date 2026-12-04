using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Serialization;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Dart.Core.Parsers;

public sealed class ParsedClashDocument
{
    public bool IsClash { get; init; }
    public List<ProxyNode> Nodes { get; init; } = [];
    public List<PolicyGroup> PolicyGroups { get; init; } = [];
    public List<string> Rules { get; init; } = [];
    public Dictionary<string, RuleProviderDef> RuleProviders { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, JsonElement>> ProxyProviders { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<string>> Hosts { get; init; } = new(StringComparer.Ordinal);
    public ProfileDnsConfig? Dns { get; init; }
}

public static class ClashYamlParser
{
    private static readonly FrozenSet<string> AlwaysStringYamlKeys = FrozenSet.ToFrozenSet(
    [
        "name", "server", "password", "uuid", "short-id", "public-key",
        "username", "auth", "auth-str", "obfs-password", "sni", "servername",
        "cipher", "path", "host", "grpc-service-name", "flow", "token",
        "private-key", "pre-shared-key", "fingerprint", "client-fingerprint"
    ], StringComparer.OrdinalIgnoreCase);

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? t_jsonBuffer;

    public static ParsedClashDocument Parse(string yamlText)
    {
        if (string.IsNullOrWhiteSpace(yamlText)) return new ParsedClashDocument();

        YamlMappingNode? root;
        try
        {
            var stream = LoadYamlStreamWithMerge(yamlText);
            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode mapping)
                return new ParsedClashDocument();
            root = mapping;
        }
        catch { return new ParsedClashDocument(); }

        var hasProxiesKey = TryGetNode(root, "proxies", out var proxiesNode) && proxiesNode is YamlSequenceNode;
        var normalizedProxyProviders = ProxyProviderValidator.NormalizeProxyProviders(ParseProxyProviders(root));
        if (!hasProxiesKey && normalizedProxyProviders.Count == 0) return new ParsedClashDocument();

        var legacyGlobalFp = NullIfEmpty(GetStr(root, "global-client-fingerprint").Trim());
        if (legacyGlobalFp != null && (legacyGlobalFp.Length > 64 || legacyGlobalFp.IndexOfAny(['\r', '\n']) >= 0))
            legacyGlobalFp = null;

        var nodes = new List<ProxyNode>();
        if (proxiesNode is YamlSequenceNode proxySeq)
            foreach (var item in proxySeq.Children)
                if (item is YamlMappingNode map && ParseProxyNode(map, legacyGlobalFp) is { } parsed)
                    nodes.Add(parsed);

        SubscriptionService.DeduplicateNodeNames(nodes);

        return new ParsedClashDocument
        {
            IsClash = true,
            Nodes = nodes,
            PolicyGroups = PolicyGroupNormalizer.NormalizePolicyGroups(
                ParseRawPolicyGroups(root),
                nodes.Select(static n => n.Name).ToList(),
                normalizedProxyProviders.Keys.ToList()),
            Rules = ParseRules(root),
            RuleProviders = ParseRuleProviders(root),
            ProxyProviders = normalizedProxyProviders,
            Hosts = ParseHosts(root),
            Dns = ParseDns(root)
        };
    }

    public static (Dictionary<string, List<string>> Hosts, ProfileDnsConfig? Dns) ParseHostsAndDns(string? yamlText)
    {
        if (string.IsNullOrWhiteSpace(yamlText) || !HasTopLevelHostsOrDns(yamlText))
            return (new Dictionary<string, List<string>>(StringComparer.Ordinal), null);

        try
        {
            var stream = LoadYamlStreamWithMerge(yamlText);
            if (stream.Documents.Count > 0 && stream.Documents[0].RootNode is YamlMappingNode root)
                return (ParseHosts(root), ParseDns(root));
        }
        catch { }
        return (new Dictionary<string, List<string>>(StringComparer.Ordinal), null);
    }

    private static bool HasTopLevelHostsOrDns(string yamlText)
    {
        foreach (var rawLine in yamlText.AsSpan().EnumerateLines())
        {
            if (rawLine.IsEmpty || rawLine[0] is ' ' or '\t' or '#') continue;
            var line = rawLine[0] == '\uFEFF' ? rawLine[1..] : rawLine;
            if (line.StartsWith("hosts:", StringComparison.Ordinal) || line.StartsWith("dns:", StringComparison.Ordinal) ||
                line.StartsWith("'hosts':", StringComparison.Ordinal) || line.StartsWith("\"hosts\":", StringComparison.Ordinal) ||
                line.StartsWith("'dns':", StringComparison.Ordinal) || line.StartsWith("\"dns\":", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static YamlStream LoadYamlStreamWithMerge(string yamlText)
    {
        using var reader = new StringReader(yamlText);
        IParser parser = new Parser(reader);
        if (yamlText.Contains("<<", StringComparison.Ordinal)) parser = new MergingParser(parser);
        var stream = new YamlStream();
        stream.Load(parser);
        return stream;
    }

    private static Dictionary<string, List<string>> ParseStringListMap(YamlMappingNode parent, string key, int maxEntries, int maxItemsPerEntry)
    {
        var dict = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (!TryGetMapping(parent, key, out var subMap)) return dict;
        foreach (var (kNode, vNode) in subMap.Children)
        {
            if (dict.Count >= maxEntries) break;
            if (kNode is not YamlScalarNode k || string.IsNullOrWhiteSpace(k.Value)) continue;
            var cleanKey = k.Value.Trim();
            if (cleanKey.Length > 512 || cleanKey.IndexOfAny(['\r', '\n']) >= 0) continue;
            var values = ExtractCleanStringList(vNode, maxItemsPerEntry);
            if (values.Count > 0) dict[cleanKey] = values;
        }
        return dict;
    }

    private static Dictionary<string, List<string>> ParseHosts(YamlMappingNode root) =>
        ParseStringListMap(root, "hosts", maxEntries: 4096, maxItemsPerEntry: 64);

    private static ProfileDnsConfig? ParseDns(YamlMappingNode root)
    {
        if (!TryGetMapping(root, "dns", out var dnsMap) || GetBool(dnsMap, "enable") == false) return null;

        var cfg = new ProfileDnsConfig
        {
            Listen = NullIfEmpty(GetStr(dnsMap, "listen").Trim()),
            DefaultNameserver = GetStrList(dnsMap, "default-nameserver") ?? [],
            Nameserver = GetStrList(dnsMap, "nameserver") ?? [],
            ProxyServerNameserver = GetStrList(dnsMap, "proxy-server-nameserver") ?? [],
            DirectNameserver = GetStrList(dnsMap, "direct-nameserver") ?? [],
            Fallback = GetStrList(dnsMap, "fallback") ?? [],
            FakeIpFilter = GetStrList(dnsMap, "fake-ip-filter") ?? [],
            NameserverPolicy = ParseStringListMap(dnsMap, "nameserver-policy", maxEntries: 2048, maxItemsPerEntry: 32)
        };
        return cfg.HasAnyEffectiveEntries ? cfg : null;
    }

    private static List<string> ExtractCleanStringList(YamlNode node, int maxItems)
    {
        var list = new List<string>();
        static void TryAdd(List<string> target, string? raw)
        {
            var v = raw?.Trim() ?? "";
            if (!string.IsNullOrEmpty(v) && v.Length <= 1024 && v.IndexOfAny(['\r', '\n']) < 0) target.Add(v);
        }

        if (node is YamlScalarNode single)
            TryAdd(list, single.Value);
        else if (node is YamlSequenceNode seq)
            foreach (var item in seq.Children)
            {
                if (list.Count >= maxItems) break;
                if (item is YamlScalarNode s) TryAdd(list, s.Value);
            }
        return list;
    }

    private static void ReadYamlTlsCommon(ProxyNode node, YamlMappingNode map, bool sniFirst, bool includeFp, string? fallbackServer = null)
    {
        var primary = GetStr(map, sniFirst ? "sni" : "servername");
        var secondary = GetStr(map, sniFirst ? "servername" : "sni");
        node.Servername = NonEmptyOr(primary, fallbackServer != null ? NonEmptyOr(secondary, fallbackServer) : secondary);
        node.Alpn = GetStrList(map, "alpn");
        if (includeFp) node.ClientFingerprint = NullIfEmpty(GetStr(map, "client-fingerprint"));
        node.SkipCertVerify = GetBool(map, "skip-cert-verify");
    }

    private static void ReadYamlTransportCommon(ProxyNode node, YamlMappingNode map, bool includeH2 = true)
    {
        node.Network = NonEmptyOr(GetStr(map, "network"), "tcp");
        node.WsOpts = ParseWsOpts(map);
        if (includeH2) node.H2Opts = ParseH2Opts(map);
        node.GrpcOpts = ParseGrpcOpts(map);
    }

    private static ProxyNode? ParseProxyNode(YamlMappingNode map, string? legacyGlobalClientFingerprint = null)
    {
        var rawType = GetStr(map, "type").Trim().ToLowerInvariant();
        var server = GetStr(map, "server").Trim();
        var port = GetInt(map, "port") ?? 0;
        if (string.IsNullOrEmpty(rawType) || string.IsNullOrEmpty(server) || port is < 1 or > 65535) return null;

        var rawProxyDict = YamlMappingToJsonDictionary(map, depth: 0);
        var node = new ProxyNode
        {
            Name = GetStr(map, "name").Trim(),
            Server = server,
            Port = port,
            Udp = GetBool(map, "udp"),
            RawProxy = rawProxyDict
        };

        switch (rawType)
        {
            case "ss" or "shadowsocks":
                node.Type = "ss";
                node.Cipher = NullIfEmpty(GetStr(map, "cipher"));
                node.Password = GetStr(map, "password");
                node.Plugin = NullIfEmpty(GetStr(map, "plugin"));
                if (TryGetMapping(map, "plugin-opts", out var pOpts)) node.PluginOpts = YamlMappingToJsonDictionary(pOpts, 1);
                break;

            case "vmess":
                node.Type = "vmess";
                node.Uuid = GetStr(map, "uuid");
                node.AlterId = GetInt(map, "alterId") ?? GetInt(map, "alterid") ?? 0;
                node.Cipher = NonEmptyOr(GetStr(map, "cipher"), "auto");
                node.Tls = GetBool(map, "tls") == true;
                ReadYamlTlsCommon(node, map, sniFirst: false, includeFp: true);
                ReadYamlTransportCommon(node, map);
                break;

            case "vless":
                node.Type = "vless";
                node.Uuid = GetStr(map, "uuid");
                node.Flow = NullIfEmpty(GetStr(map, "flow"));
                if (TryGetMapping(map, "reality-opts", out var rMap))
                    node.Reality = new RealityOptions { PublicKey = GetStr(rMap, "public-key"), ShortId = GetStr(rMap, "short-id") };
                node.Tls = GetBool(map, "tls") == true || !string.IsNullOrEmpty(node.Reality?.PublicKey);
                ReadYamlTlsCommon(node, map, sniFirst: false, includeFp: true);
                ReadYamlTransportCommon(node, map);
                break;

            case "trojan":
                node.Type = "trojan";
                node.Password = GetStr(map, "password");
                node.Tls = true;
                ReadYamlTlsCommon(node, map, sniFirst: true, includeFp: true, fallbackServer: server);
                ReadYamlTransportCommon(node, map, includeH2: false);
                break;

            case "hysteria2" or "hy2":
                node.Type = "hysteria2";
                node.Password = NonEmptyOr(GetStr(map, "password"), GetStr(map, "auth"));
                node.Obfs = NullIfEmpty(GetStr(map, "obfs"));
                node.ObfsPassword = NullIfEmpty(GetStr(map, "obfs-password"));
                ReadYamlTlsCommon(node, map, sniFirst: true, includeFp: false);
                node.Up = NullIfEmpty(GetStr(map, "up"));
                node.Down = NullIfEmpty(GetStr(map, "down"));
                break;

            case "hysteria":
                node.Type = "hysteria";
                node.AuthStr = NonEmptyOr(GetStr(map, "auth-str"), NonEmptyOr(GetStr(map, "auth_str"), GetStr(map, "auth")));
                node.Obfs = NullIfEmpty(GetStr(map, "obfs"));
                ReadYamlTlsCommon(node, map, sniFirst: true, includeFp: false);
                node.Up = NullIfEmpty(GetStr(map, "up"));
                node.Down = NullIfEmpty(GetStr(map, "down"));
                break;

            case "anytls":
                node.Type = "anytls";
                node.Password = GetStr(map, "password");
                ReadYamlTlsCommon(node, map, sniFirst: true, includeFp: true, fallbackServer: server);
                node.IdleCheck = NullIfEmpty(GetStr(map, "idle-session-check-interval"));
                node.IdleTimeout = NullIfEmpty(GetStr(map, "idle-session-timeout"));
                node.MinIdleSession = GetInt(map, "min-idle-session");
                break;

            case "tuic":
                node.Type = "tuic";
                node.Uuid = GetStr(map, "uuid");
                node.Password = GetStr(map, "password");
                node.CongestionControl = NonEmptyOr(GetStr(map, "congestion-controller"), NonEmptyOr(GetStr(map, "congestion-control"), "bbr"));
                node.UdpRelayMode = NonEmptyOr(GetStr(map, "udp-relay-mode"), "native");
                ReadYamlTlsCommon(node, map, sniFirst: true, includeFp: false);
                break;

            case "socks5" or "socks":
                node.Type = "socks";
                node.Username = NullIfEmpty(GetStr(map, "username"));
                node.Password = NullIfEmpty(GetStr(map, "password"));
                break;

            case "http" or "https":
                node.Type = "http";
                node.Username = NullIfEmpty(GetStr(map, "username"));
                node.Password = NullIfEmpty(GetStr(map, "password"));
                node.Tls = GetBool(map, "tls") == true || rawType == "https";
                node.Servername = NullIfEmpty(GetStr(map, "sni"));
                node.SkipCertVerify = GetBool(map, "skip-cert-verify");
                break;

            default:
                node.Type = rawType;
                break;
        }

        // Mihomo v1.19+ removed top-level global-client-fingerprint: migrate legacy value down to uTLS nodes that omitted one.
        if (!string.IsNullOrEmpty(legacyGlobalClientFingerprint) &&
            string.IsNullOrEmpty(node.ClientFingerprint) &&
            SupportsUtlsFingerprint(node) &&
            (!rawProxyDict.TryGetValue("client-fingerprint", out var existingFp) ||
             existingFp.ValueKind != JsonValueKind.String ||
             string.IsNullOrWhiteSpace(existingFp.GetString())))
        {
            node.ClientFingerprint = legacyGlobalClientFingerprint;
            rawProxyDict["client-fingerprint"] = JsonSerializer.SerializeToElement(legacyGlobalClientFingerprint, DartJsonContext.Compact.String);
        }

        return node;
    }

    private static bool SupportsUtlsFingerprint(ProxyNode node) =>
        node.Type is "trojan" or "anytls" ||
        (node.Type is "vless" or "vmess" && (node.Tls == true || node.Reality != null));

    private static WsOptions? ParseWsOpts(YamlMappingNode parent)
    {
        if (!TryGetMapping(parent, "ws-opts", out var m)) return null;
        Dictionary<string, string>? headers = null;
        if (TryGetMapping(m, "headers", out var hMap))
        {
            headers = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (kNode, vNode) in hMap.Children)
                if (kNode is YamlScalarNode k && vNode is YamlScalarNode v && !string.IsNullOrEmpty(k.Value))
                    headers[k.Value] = v.Value ?? "";
        }
        return new WsOptions { Path = NonEmptyOr(GetStr(m, "path"), "/"), Headers = headers };
    }

    private static H2Options? ParseH2Opts(YamlMappingNode parent) =>
        TryGetMapping(parent, "h2-opts", out var m)
            ? new H2Options { Path = NonEmptyOr(GetStr(m, "path"), "/"), Host = GetStrList(m, "host") }
            : null;

    private static GrpcOptions? ParseGrpcOpts(YamlMappingNode parent) =>
        TryGetMapping(parent, "grpc-opts", out var m)
            ? new GrpcOptions { ServiceName = NonEmptyOr(GetStr(m, "grpc-service-name"), GetStr(m, "serviceName")) }
            : null;

    private static List<PolicyGroup> ParseRawPolicyGroups(YamlMappingNode root)
    {
        var list = new List<PolicyGroup>();
        if (!TryGetNode(root, "proxy-groups", out var node) || node is not YamlSequenceNode seq) return list;

        foreach (var child in seq.Children)
        {
            if (child is not YamlMappingNode m) continue;
            list.Add(new PolicyGroup
            {
                Name = GetStr(m, "name"),
                Type = NonEmptyOr(GetStr(m, "type"), "select"),
                Members = GetStrList(m, "proxies") ?? [],
                Providers = GetStrList(m, "use"),
                Default = NullIfEmpty(GetStr(m, "default")),
                Url = NullIfEmpty(GetStr(m, "url")),
                Interval = PolicyGroupNormalizer.ParseDurationSeconds(GetStr(m, "interval")),
                Timeout = GetInt(m, "timeout"),
                Tolerance = GetInt(m, "tolerance"),
                Lazy = GetBool(m, "lazy"),
                DisableUdp = GetBool(m, "disable-udp"),
                IncludeAll = GetBool(m, "include-all"),
                IncludeAllProxies = GetBool(m, "include-all-proxies"),
                IncludeAllProviders = GetBool(m, "include-all-providers"),
                Hidden = GetBool(m, "hidden"),
                Filter = NullIfEmpty(GetStr(m, "filter")),
                ExcludeFilter = NullIfEmpty(GetStr(m, "exclude-filter")),
                ExcludeType = NullIfEmpty(GetStr(m, "exclude-type")),
                ExpectedStatus = NullIfEmpty(GetStr(m, "expected-status")),
                EmptyFallback = NullIfEmpty(GetStr(m, "empty-fallback")),
                Icon = NullIfEmpty(GetStr(m, "icon")),
                MaxFailedTimes = GetInt(m, "max-failed-times"),
                Strategy = NullIfEmpty(GetStr(m, "strategy"))
            });
        }
        return list;
    }

    private static List<string> ParseRules(YamlMappingNode root)
    {
        var list = new List<string>();
        if (!TryGetNode(root, "rules", out var node) || node is not YamlSequenceNode seq) return list;
        foreach (var item in seq.Children)
            if (item is YamlScalarNode s && !string.IsNullOrWhiteSpace(s.Value)) list.Add(s.Value.Trim());
        return list;
    }

    private static Dictionary<string, RuleProviderDef> ParseRuleProviders(YamlMappingNode root)
    {
        var dict = new Dictionary<string, RuleProviderDef>(StringComparer.Ordinal);
        if (!TryGetMapping(root, "rule-providers", out var rpMap)) return dict;

        foreach (var (kNode, vNode) in rpMap.Children)
        {
            if (kNode is not YamlScalarNode k || string.IsNullOrWhiteSpace(k.Value) || vNode is not YamlMappingNode m) continue;
            var rawInterval = GetInt(m, "interval");
            var rawProxy = GetStr(m, "proxy").Trim();
            if (rawProxy.Length > 256 || rawProxy.IndexOfAny(['\r', '\n', ',']) >= 0) rawProxy = "";
            dict[k.Value.Trim()] = new RuleProviderDef
            {
                Type = NonEmptyOr(GetStr(m, "type"), "http"),
                Behavior = NonEmptyOr(GetStr(m, "behavior"), "classical"),
                Url = GetStr(m, "url"),
                Format = NonEmptyOr(GetStr(m, "format"), "yaml"),
                Interval = rawInterval is > 0 ? rawInterval : null,
                Path = ProxyProviderValidator.SafeProviderPath(GetStr(m, "path")),
                Proxy = NullIfEmpty(rawProxy)
            };
        }
        return dict;
    }

    private static Dictionary<string, Dictionary<string, JsonElement>> ParseProxyProviders(YamlMappingNode root)
    {
        var dict = new Dictionary<string, Dictionary<string, JsonElement>>(StringComparer.Ordinal);
        if (!TryGetMapping(root, "proxy-providers", out var ppMap)) return dict;
        foreach (var (kNode, vNode) in ppMap.Children)
            if (kNode is YamlScalarNode k && !string.IsNullOrWhiteSpace(k.Value) && vNode is YamlMappingNode m)
                dict[k.Value.Trim()] = YamlMappingToJsonDictionary(m, 0);
        return dict;
    }

    private static ArrayBufferWriter<byte> RentThreadBuffer()
    {
        var buf = t_jsonBuffer ??= new ArrayBufferWriter<byte>(1024);
        buf.ResetWrittenCount();
        return buf;
    }

    public static Dictionary<string, JsonElement> YamlMappingToJsonDictionary(YamlMappingNode map, int depth)
    {
        var dict = new Dictionary<string, JsonElement>(map.Children.Count, StringComparer.Ordinal);
        if (depth > 24 || map.Children.Count == 0) return dict;

        var buffer = RentThreadBuffer();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteYamlToJson(writer, map, depth);
        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        foreach (var prop in doc.RootElement.EnumerateObject())
            dict[prop.Name] = prop.Value.Clone();
        return dict;
    }

    private static void WriteYamlToJson(Utf8JsonWriter writer, YamlNode node, int depth, string? propertyName = null)
    {
        if (depth > 24) { writer.WriteNullValue(); return; }
        switch (node)
        {
            case YamlScalarNode scalar:
                WriteScalarToJson(writer, scalar, propertyName);
                break;
            case YamlSequenceNode seq:
                writer.WriteStartArray();
                var count = 0;
                foreach (var child in seq.Children)
                {
                    if (count++ >= 100_000) break;
                    WriteYamlToJson(writer, child, depth + 1);
                }
                writer.WriteEndArray();
                break;
            case YamlMappingNode map:
                writer.WriteStartObject();
                foreach (var (kNode, vNode) in map.Children)
                {
                    if (kNode is not YamlScalarNode k || string.IsNullOrEmpty(k.Value) || k.Value is "__proto__" or "prototype" or "constructor")
                        continue;
                    writer.WritePropertyName(k.Value);
                    WriteYamlToJson(writer, vNode, depth + 1, k.Value);
                }
                writer.WriteEndObject();
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }

    private static void WriteScalarToJson(Utf8JsonWriter writer, YamlScalarNode scalar, string? propertyName = null)
    {
        var val = scalar.Value;
        if (val == null) { writer.WriteNullValue(); return; }
        if (scalar.Style is ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted or ScalarStyle.Literal or ScalarStyle.Folded)
        { writer.WriteStringValue(val); return; }
        if (val is "null" or "~" or "") { writer.WriteNullValue(); return; }
        if (!string.IsNullOrEmpty(propertyName) && AlwaysStringYamlKeys.Contains(propertyName)) { writer.WriteStringValue(val); return; }
        if (val.Equals("true", StringComparison.OrdinalIgnoreCase)) { writer.WriteBooleanValue(true); return; }
        if (val.Equals("false", StringComparison.OrdinalIgnoreCase)) { writer.WriteBooleanValue(false); return; }

        // Preserve leading-zero numeric tokens (e.g. hex short-id 01234567 or PIN passwords 001234) as strings
        var hasLeadingZero = val.Length > 1 && val[0] == '0' && val[1] != '.';
        if (!hasLeadingZero && long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
        { writer.WriteNumberValue(l); return; }
        if (!hasLeadingZero && val.Contains('.') && double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d))
        { writer.WriteNumberValue(d); return; }
        writer.WriteStringValue(val);
    }

    private static bool TryGetNode(YamlMappingNode map, string key, out YamlNode value)
    {
        foreach (var (kNode, vNode) in map.Children)
            if (kNode is YamlScalarNode s && string.Equals(s.Value, key, StringComparison.Ordinal)) { value = vNode; return true; }
        value = null!;
        return false;
    }

    private static bool TryGetMapping(YamlMappingNode map, string key, out YamlMappingNode child)
    {
        if (TryGetNode(map, key, out var n) && n is YamlMappingNode m) { child = m; return true; }
        child = null!;
        return false;
    }

    private static string GetStr(YamlMappingNode map, string key) =>
        TryGetNode(map, key, out var n) && n is YamlScalarNode s ? s.Value ?? "" : "";

    private static int? GetInt(YamlMappingNode map, string key) =>
        int.TryParse(GetStr(map, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static bool? GetBool(YamlMappingNode map, string key)
    {
        var s = GetStr(map, key);
        if (s.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        return null;
    }

    private static List<string>? GetStrList(YamlMappingNode map, string key)
    {
        if (!TryGetNode(map, key, out var n)) return null;
        if (n is YamlSequenceNode seq)
        {
            var list = seq.Children.OfType<YamlScalarNode>().Select(static s => s.Value?.Trim() ?? "").Where(static s => !string.IsNullOrEmpty(s)).ToList();
            return list.Count > 0 ? list : null;
        }
        return n is YamlScalarNode single && !string.IsNullOrWhiteSpace(single.Value) ? [single.Value.Trim()] : null;
    }

    private static string NonEmptyOr(string? a, string fallback) => !string.IsNullOrWhiteSpace(a) ? a : fallback;
    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
