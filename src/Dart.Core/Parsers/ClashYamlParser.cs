using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Serialization;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using SC = System.StringComparer;

namespace Dart.Core.Parsers;

public sealed class ParsedClashDocument {
    public bool IsClash { get; init; } public List<ProxyNode> Nodes { get; init; } = [];
    public List<PolicyGroup> PolicyGroups { get; init; } = []; public List<string> Rules { get; init; } = [];
    public Dictionary<string, RuleProviderDef> RuleProviders { get; init; } = new(SC.Ordinal);
    public Dictionary<string, Dictionary<string, JsonElement>> ProxyProviders { get; init; } = new(SC.Ordinal);
    public Dictionary<string, List<string>> Hosts { get; init; } = new(SC.Ordinal); public ProfileDnsConfig? Dns { get; init; } }

public static class ClashYamlParser {
    public const int MaxMergedYamlParsingEvents = 4_000_000;
    private const StringComparison Ord = StringComparison.Ordinal, Ci = StringComparison.OrdinalIgnoreCase;
    private static readonly FrozenSet<string> AlwaysStringYamlKeys = (
        "name server password uuid short-id public-key username auth auth-str obfs obfs-password sni servername " +
        "cipher path host grpc-service-name flow network token private-key pre-shared-key fingerprint client-fingerprint")
        .Split(' ').ToFrozenSet(SC.OrdinalIgnoreCase);
    [ThreadStatic] private static ArrayBufferWriter<byte>? t_jsonBuffer;

    public static ParsedClashDocument Parse(string yamlText) {
        if (string.IsNullOrWhiteSpace(yamlText)) return new();
        var hasFast = TryExtractSimpleTopLevelRules(yamlText, out var fastRules, out var yamlForDom);
        var root = hasFast ? TryLoadRootMapping(yamlForDom) : null;
        if (root == null) { hasFast = false; if ((root = TryLoadRootMapping(yamlText)) == null) return new(); }
        // Batch 1 (retained): only proxies + proxy-providers so RawProxy does not retain rules/metadata JSON memory.
        JsonElement retained;
        using (var d = YamlSubsetToJsonDoc(root, static k => k is "proxies" or "proxy-providers")) retained = d.RootElement.Clone();
        var hasProxies = retained.TryGetProperty("proxies", out var proxiesEl) && proxiesEl.ValueKind == JsonValueKind.Array;
        var providers = ProxyProviderValidator.NormalizeProxyProviders(ParseProxyProviders(retained));
        if (!hasProxies && providers.Count == 0) return new();
        using var metaDoc = YamlSubsetToJsonDoc(root, k =>
            k is "global-client-fingerprint" or "proxy-groups" or "rule-providers" or "hosts" or "dns" || (!hasFast && k == "rules"));
        var meta = metaDoc.RootElement;
        var legacyFp = NullIfEmpty(JStr(meta, "global-client-fingerprint").Trim()) is { Length: <= 64 } fp &&
            fp.IndexOfAny(['\r', '\n']) < 0 ? fp : null;
        var nodes = hasProxies ? proxiesEl.EnumerateArray().Where(static x => x.ValueKind == JsonValueKind.Object)
            .Select(x => HydrateProxyNode(x, legacyFp)).OfType<ProxyNode>().ToList() : [];
        SubscriptionService.DeduplicateNodeNames(nodes);
        return new() {
            IsClash = true, Nodes = nodes,
            PolicyGroups = PolicyGroupNormalizer.NormalizePolicyGroups(
                ParseRawPolicyGroups(meta), nodes.Select(static n => n.Name).ToList(), providers.Keys.ToList()),
            Rules = hasFast ? fastRules : (JStrList(meta, "rules") ?? []), RuleProviders = ParseRuleProviders(meta),
            ProxyProviders = providers, Hosts = ParseStringListMap(meta, "hosts", 4096, 64), Dns = ParseDns(meta) };
    }

    public static (Dictionary<string, List<string>> Hosts, ProfileDnsConfig? Dns) ParseHostsAndDns(string? yamlText) {
        if (string.IsNullOrWhiteSpace(yamlText) || !HasTopLevelHostsOrDns(yamlText) || TryLoadRootMapping(yamlText) is not { } root)
            return (new(SC.Ordinal), null);
        using var doc = YamlSubsetToJsonDoc(root, static k => k is "hosts" or "dns");
        return (ParseStringListMap(doc.RootElement, "hosts", 4096, 64), ParseDns(doc.RootElement));
    }

    private static YamlMappingNode? TryLoadRootMapping(string yamlText) {
        try {
            using var reader = new StringReader(yamlText); IParser p = new Parser(reader);
            if (HasPotentialYamlMergeKey(yamlText)) p = new MergingParser(p, MaxMergedYamlParsingEvents);
            var stream = new YamlStream(); stream.Load(p);
            return stream.Documents.Count > 0 && stream.Documents[0].RootNode is YamlMappingNode m ? m : null;
        } catch { return null; }
    }

    // Fast slicer for plain top-level `rules:` block sequences (bypasses 150k-300k YamlDotNet events on large rule lists).
    private static bool TryExtractSimpleTopLevelRules(string yamlText, out List<string> rules, out string strippedYaml) {
        rules = []; strippedYaml = ""; var span = yamlText.AsSpan();
        int pos = 0, len = span.Length, blockStart = -1, blockEnd = -1;
        while (pos < len) {
            var lineStart = pos; var nl = span[pos..].IndexOfAny('\r', '\n'); var lineEnd = nl >= 0 ? pos + nl : len;
            var nextPos = nl < 0 ? len : lineEnd + (lineEnd + 1 < len && span[lineEnd] == '\r' && span[lineEnd + 1] == '\n' ? 2 : 1);
            var line = span[lineStart..lineEnd]; if (lineStart == 0 && line.Length > 0 && line[0] == '\uFEFF') line = line[1..];
            if (blockStart < 0) {
                if (!line.IsEmpty && line[0] is not (' ' or '\t' or '#') && TryMatchKeyHeader(line, "rules", out var after)) {
                    if (after.Trim() is { IsEmpty: false } rem && rem[0] != '#') return false;
                    blockStart = lineStart; blockEnd = nextPos;
                    rules = new List<string>(Math.Max(16, (len - blockStart) / 36));
                }
            }
            else if (blockEnd == lineStart) {
                if (line.IsEmpty || line[0] == '#') { blockEnd = pos = nextPos; continue; }
                if (line.StartsWith("---", Ord) || line.StartsWith("...", Ord)) return false;
                if (line[0] is not (' ' or '\t' or '-'))
                { if (TryMatchKeyHeader(line, "rules", out _)) return false; pos = nextPos; continue; }
                var trimmed = line.Trim(); if (trimmed.IsEmpty || trimmed[0] == '#') { blockEnd = pos = nextPos; continue; }
                if (!trimmed.StartsWith("- ", Ord)) return false;
                var val = trimmed[2..].TrimStart();
                if (val.IsEmpty || val[0] is '&' or '*' or '[' or '{' or '|' or '>' or '!' or '?') return false;
                ReadOnlySpan<char> ext;
                if (val[0] is '\'' or '"') {
                    if (val.Length < 2 || val[^1] != val[0] || (val[0] == '\''
                            ? val[1..^1].IndexOf('\'') >= 0 : val[1..^1].IndexOfAny('\\', '"') >= 0)) return false;
                    ext = val[1..^1].Trim();
                }
                else if (val.Contains(" #", Ord) || val.Contains(": ", Ord) || val[^1] == ':' || val.IndexOf('\t') >= 0) return false;
                else ext = val.Trim();
                if (!ext.IsEmpty) rules.Add(ext.ToString()); blockEnd = nextPos;
            }
            else if (!line.IsEmpty && line[0] is not (' ' or '\t' or '#') && TryMatchKeyHeader(line, "rules", out _)) return false;
            pos = nextPos;
        }
        if (blockStart < 0 || rules.Count == 0) return false;
        strippedYaml = string.Concat(span[..blockStart], span[blockEnd..]); return true;
    }

    internal static bool HasTopLevelHostsOrDns(string yamlText) {
        var saw = false;
        foreach (var raw in yamlText.AsSpan().EnumerateLines()) {
            var line = raw.Length > 0 && raw[0] == '\uFEFF' ? raw[1..] : raw;
            if (!saw && line.TrimStart() is { IsEmpty: false } first && (saw = true) && first[0] == '{')
                return ((string[])["\"hosts\"", "'hosts'", "hosts:", "\"dns\"", "'dns'", "dns:"])
                    .Any(k => yamlText.Contains(k, Ord));
            if (!line.IsEmpty && line[0] is not (' ' or '\t' or '#') &&
                (TryMatchKeyHeader(line, "hosts", out _) || TryMatchKeyHeader(line, "dns", out _))) return true;
        }
        return false;
    }

    private static bool TryMatchKeyHeader(ReadOnlySpan<char> line, string key, out ReadOnlySpan<char> afterColon) {
        afterColon = [];
        var rest = line.StartsWith(key, Ord) ? line[key.Length..]
            : line.Length >= key.Length + 2 && line[0] is '\'' or '"' && line[1..].StartsWith(key, Ord) &&
              line[key.Length + 1] == line[0] ? line[(key.Length + 2)..] : default;
        if (rest.IsEmpty) return false;
        var i = 0; while (i < rest.Length && rest[i] is ' ' or '\t') i++;
        if (i >= rest.Length || rest[i] != ':') return false;
        afterColon = rest[(i + 1)..]; return true;
    }

    internal static bool HasPotentialYamlMergeKey(ReadOnlySpan<char> yaml) {
        for (int idx = 0, f; idx < yaml.Length && (f = yaml[idx..].IndexOf("<<", Ord)) >= 0; idx += f + 2) {
            var pos = idx + f + 2; if (pos < yaml.Length && yaml[pos] is '\'' or '"') pos++;
            while (pos < yaml.Length && yaml[pos] is ' ' or '\t') pos++;
            if (pos < yaml.Length && yaml[pos] == ':') return true;
        }
        return false;
    }

    private static ProxyNode? HydrateProxyNode(JsonElement el, string? legacyFp) {
        string S(string k) => JStr(el, k); string? N(string k) => NullIfEmpty(JStr(el, k));
        int? I(string k) => JInt(el, k); bool? B(string k) => JBool(el, k);
        var rawType = S("type").Trim().ToLowerInvariant(); var server = StripIpv6Brackets(S("server").Trim());
        var port = I("port") ?? 0;
        if (string.IsNullOrEmpty(rawType) || string.IsNullOrEmpty(server) || port is < 1 or > 65535) return null;
        var fbSni = IPAddress.TryParse(server, out _) ? null : server; var raw = ToDict(el);
        var dp = N("dialer-proxy") ?? N("detour");
        var n = new ProxyNode { Name = S("name").Trim(), Server = server, Port = port, Udp = B("udp"), RawProxy = raw,
            DialerProxy = dp != null && !dp.Equals("direct", StringComparison.OrdinalIgnoreCase) ? dp : null };
        void Tls(bool sniFirst, bool fp, string? fb = null) {
            var (p1, p2) = sniFirst ? (S("sni"), S("servername")) : (S("servername"), S("sni"));
            n.Servername = NonEmptyOr(p1, fb != null ? NonEmptyOr(p2, fb) : p2);
            n.Alpn = JStrList(el, "alpn"); n.SkipCertVerify = B("skip-cert-verify");
            if (fp) n.ClientFingerprint = N("client-fingerprint");
        }
        void Transport(bool h2 = true) {
            n.Network = NonEmptyOr(S("network"), "tcp");
            if (JObj(el, "ws-opts") is { } ws) {
                var hdrs = JObj(ws, "headers") is { } hEl ? hEl.EnumerateObject()
                    .Select(static p => (p.Name, Val: ScalarStr(p.Value)))
                    .Where(static x => !string.IsNullOrEmpty(x.Name) && x.Val != null)
                    .Aggregate(new Dictionary<string, string>(SC.Ordinal), static (d, x) => { d[x.Name] = x.Val!; return d; }) : null;
                n.WsOpts = new() { Path = NonEmptyOr(JStr(ws, "path"), "/"), Headers = hdrs };
            }
            if (h2 && JObj(el, "h2-opts") is { } o)
                n.H2Opts = new() { Path = NonEmptyOr(JStr(o, "path"), "/"), Host = JStrList(o, "host") };
            if (JObj(el, "grpc-opts") is { } g)
                n.GrpcOpts = new() { ServiceName = NonEmptyOr(JStr(g, "grpc-service-name"), JStr(g, "serviceName")) };
        }
        switch (rawType) {
            case "ss" or "shadowsocks":
                n.Type = "ss"; n.Cipher = N("cipher"); n.Password = S("password"); n.Plugin = N("plugin");
                if (JObj(el, "plugin-opts") is { } po) n.PluginOpts = ToDict(po); break;
            case "vmess":
                n.Type = "vmess"; n.Uuid = S("uuid"); n.AlterId = I("alterId") ?? I("alterid") ?? 0;
                n.Cipher = NonEmptyOr(S("cipher"), "auto"); n.Tls = B("tls") == true; Tls(false, true); Transport(); break;
            case "vless":
                n.Type = "vless"; n.Uuid = S("uuid"); n.Flow = N("flow");
                n.PacketEncoding = CoreConfigBuilder.NormalizePacketEncodingValue(S("packet-encoding"));
                if (JObj(el, "reality-opts") is { } ro)
                    n.Reality = new() { PublicKey = JStr(ro, "public-key"), ShortId = JStr(ro, "short-id") };
                n.Tls = B("tls") == true || !string.IsNullOrEmpty(n.Reality?.PublicKey); Tls(false, true); Transport(); break;
            case "trojan":
                n.Type = "trojan"; n.Password = S("password"); n.Tls = true; Tls(true, true, fbSni); Transport(false); break;
            case "hysteria2" or "hy2":
                n.Type = "hysteria2"; n.Password = NonEmptyOr(S("password"), S("auth")); n.Obfs = N("obfs");
                n.ObfsPassword = N("obfs-password"); Tls(true, false); n.Up = N("up"); n.Down = N("down"); break;
            case "hysteria":
                n.Type = "hysteria"; n.AuthStr = NonEmptyOr(S("auth-str"), NonEmptyOr(S("auth_str"), S("auth")));
                n.Obfs = N("obfs"); Tls(true, false); n.Up = N("up"); n.Down = N("down"); break;
            case "anytls":
                n.Type = "anytls"; n.Password = S("password"); Tls(true, true, fbSni); n.MinIdleSession = I("min-idle-session");
                n.IdleCheck = N("idle-session-check-interval"); n.IdleTimeout = N("idle-session-timeout"); break;
            case "tuic":
                n.Type = "tuic"; n.Uuid = S("uuid"); n.Password = S("password"); Tls(true, false);
                n.CongestionControl = NonEmptyOr(S("congestion-controller"), NonEmptyOr(S("congestion-control"), "bbr"));
                n.UdpRelayMode = NonEmptyOr(S("udp-relay-mode"), "native"); break;
            case "halo":
                n.Type = "halo"; n.Password = S("password");
                n.Flow = NullIfEmpty(S("flow").Trim().ToLowerInvariant());
                n.Network = NullIfEmpty(S("network").Trim().ToLowerInvariant());
                n.PortHopInterval = I("port-hop-interval") is >= 0 and var phi ? phi : null;
                n.Obfs = N("obfs"); n.ObfsPassword = N("obfs-password");
                Tls(true, false);
                var hWs = JObj(el, "ws-opts");
                if (string.IsNullOrWhiteSpace(n.Servername) && hWs is { } wsEl && JObj(wsEl, "headers") is { } hdrEl)
                    foreach (var hpProp in hdrEl.EnumerateObject())
                        if (hpProp.Name.Equals("host", Ci) && NullIfEmpty(ScalarStr(hpProp.Value)?.Trim()) is { } hsni)
                            { n.Servername = hsni; break; }
                n.Servername = NullIfEmpty(n.Servername?.Trim());
                var h2Obj = JObj(el, "h2-opts");
                var hPath = h2Obj is { } ho ? JStr(ho, "path")
                    : JObj(el, "http-opts") is { } htp ? JStrList(htp, "path")?.FirstOrDefault() ?? ""
                    : hWs is { } wsP ? JStr(wsP, "path") : "";
                if (hPath.Trim() is { Length: > 0 } hp && hp != "/")
                    n.H2Opts = new() { Path = hp, Host = h2Obj is { } h2h ? JStrList(h2h, "host") : null };
                break;
            case "socks5" or "socks": n.Type = "socks"; n.Username = N("username"); n.Password = N("password"); break;
            case "http" or "https":
                n.Type = "http"; n.Username = N("username"); n.Password = N("password"); n.Servername = N("sni");
                n.Tls = B("tls") == true || rawType == "https"; n.SkipCertVerify = B("skip-cert-verify"); break;
            default: n.Type = rawType; break;
        }
        if (!string.IsNullOrEmpty(legacyFp) && string.IsNullOrEmpty(n.ClientFingerprint) &&
            (n.Type is "trojan" or "anytls" || (n.Type is "vless" or "vmess" && (n.Tls == true || n.Reality != null))) &&
            (!raw.TryGetValue("client-fingerprint", out var fpEl) || fpEl.ValueKind != JsonValueKind.String ||
             string.IsNullOrWhiteSpace(fpEl.GetString()))) {
            n.ClientFingerprint = legacyFp;
            raw["client-fingerprint"] = JsonSerializer.SerializeToElement(legacyFp, DartJsonContext.Compact.String);
        }
        return n;
    }

    private static List<PolicyGroup> ParseRawPolicyGroups(JsonElement root) =>
        !root.TryGetProperty("proxy-groups", out var seq) || seq.ValueKind != JsonValueKind.Array ? []
            : seq.EnumerateArray().Where(static m => m.ValueKind == JsonValueKind.Object).Select(static m => {
                string? N(string k) => NullIfEmpty(JStr(m, k));
                return new PolicyGroup {
                    Name = JStr(m, "name"), Type = NonEmptyOr(JStr(m, "type"), "select"),
                    Members = JStrList(m, "proxies") ?? [], Providers = JStrList(m, "use"), Default = N("default"), Url = N("url"),
                    Interval = PolicyGroupNormalizer.ParseDurationSeconds(JStr(m, "interval")), Timeout = JInt(m, "timeout"),
                    Tolerance = JInt(m, "tolerance"), Lazy = JBool(m, "lazy"), DisableUdp = JBool(m, "disable-udp"),
                    IncludeAll = JBool(m, "include-all"), IncludeAllProxies = JBool(m, "include-all-proxies"),
                    IncludeAllProviders = JBool(m, "include-all-providers"), Hidden = JBool(m, "hidden"), Filter = N("filter"),
                    ExcludeFilter = N("exclude-filter"), ExcludeType = N("exclude-type"), ExpectedStatus = N("expected-status"),
                    EmptyFallback = N("empty-fallback"), Icon = N("icon"), MaxFailedTimes = JInt(m, "max-failed-times"),
                    Strategy = N("strategy") };
            }).ToList();

    private static Dictionary<string, RuleProviderDef> ParseRuleProviders(JsonElement root) {
        var dict = new Dictionary<string, RuleProviderDef>(SC.Ordinal);
        if (JObj(root, "rule-providers") is not { } rpMap) return dict;
        foreach (var p in rpMap.EnumerateObject()) {
            if (string.IsNullOrWhiteSpace(p.Name) || p.Value.ValueKind != JsonValueKind.Object) continue;
            var rp = JStr(p.Value, "proxy").Trim() is { Length: <= 256 } x && x.IndexOfAny(['\r', '\n', ',']) < 0 ? x : "";
            dict[p.Name.Trim()] = new() {
                Type = NonEmptyOr(JStr(p.Value, "type"), "http"), Behavior = NonEmptyOr(JStr(p.Value, "behavior"), "classical"),
                Url = JStr(p.Value, "url"), Format = NonEmptyOr(JStr(p.Value, "format"), "yaml"),
                Interval = JInt(p.Value, "interval") is > 0 and var iv ? iv : null,
                Path = ProxyProviderValidator.SafeProviderPath(JStr(p.Value, "path")), Proxy = NullIfEmpty(rp) };
        }
        return dict;
    }
    private static Dictionary<string, Dictionary<string, JsonElement>> ParseProxyProviders(JsonElement root) =>
        JObj(root, "proxy-providers") is not { } m ? new(SC.Ordinal)
            : m.EnumerateObject().Where(static p => !string.IsNullOrWhiteSpace(p.Name) && p.Value.ValueKind == JsonValueKind.Object)
                .ToDictionary(static p => p.Name.Trim(), static p => ToDict(p.Value), SC.Ordinal);

    private static Dictionary<string, List<string>> ParseStringListMap(JsonElement parent, string key, int maxEntries, int maxItems) {
        var dict = new Dictionary<string, List<string>>(SC.Ordinal);
        if (JObj(parent, key) is not { } sub) return dict;
        foreach (var p in sub.EnumerateObject())
            if (dict.Count < maxEntries && !string.IsNullOrWhiteSpace(p.Name) && p.Name.Trim() is { Length: <= 512 } k &&
                k.IndexOfAny(['\r', '\n']) < 0 && ExtractCleanList(p.Value, maxItems) is { Count: > 0 } v) dict[k] = v;
        return dict;
    }

    private static ProfileDnsConfig? ParseDns(JsonElement root) =>
        JObj(root, "dns") is { } d && JBool(d, "enable") != false && new ProfileDnsConfig {
            Listen = NullIfEmpty(JStr(d, "listen").Trim()), DefaultNameserver = JStrList(d, "default-nameserver") ?? [],
            Nameserver = JStrList(d, "nameserver") ?? [], ProxyServerNameserver = JStrList(d, "proxy-server-nameserver") ?? [],
            DirectNameserver = JStrList(d, "direct-nameserver") ?? [], Fallback = JStrList(d, "fallback") ?? [],
            FakeIpFilter = JStrList(d, "fake-ip-filter") ?? [],
            NameserverPolicy = ParseStringListMap(d, "nameserver-policy", 2048, 32),
            ProxyServerNameserverPolicy = ParseStringListMap(d, "proxy-server-nameserver-policy", 2048, 32)
        } is { HasAnyEffectiveEntries: true } cfg ? cfg : null;

    public static Dictionary<string, JsonElement> YamlMappingToJsonDictionary(YamlMappingNode map, int depth) {
        if (depth > 24 || map.Children.Count == 0) return new(SC.Ordinal);
        using var doc = YamlSubsetToJsonDoc(map, null, depth); return ToDict(doc.RootElement.Clone());
    }
    private static JsonDocument YamlSubsetToJsonDoc(YamlMappingNode map, Func<string, bool>? filter, int depth = 0) {
        var buf = t_jsonBuffer ??= new ArrayBufferWriter<byte>(4096); buf.ResetWrittenCount();
        try {
            using (var w = new Utf8JsonWriter(buf)) WriteYamlMap(w, map, depth, false, filter);
            return JsonDocument.Parse(buf.WrittenMemory);
        } finally { if (buf.Capacity > 2 * 1024 * 1024) t_jsonBuffer = null; }
    }
    private static void WriteYamlMap(
        Utf8JsonWriter w, YamlMappingNode map, int depth, bool forceStr, Func<string, bool>? filter = null) {
        w.WriteStartObject();
        foreach (var (kn, vn) in map.Children)
            if (kn is YamlScalarNode k && !string.IsNullOrEmpty(k.Value) &&
                k.Value is not ("__proto__" or "prototype" or "constructor") && (filter == null || filter(k.Value)))
            { w.WritePropertyName(k.Value); WriteYamlToJson(w, vn, depth + 1, k.Value, forceStr); }
        w.WriteEndObject();
    }
    private static void WriteYamlToJson(Utf8JsonWriter w, YamlNode node, int depth, string? prop = null, bool forceStr = false) {
        if (depth > 24) { w.WriteNullValue(); return; }
        switch (node) {
            case YamlScalarNode s: WriteScalarToJson(w, s, prop, forceStr); break;
            case YamlSequenceNode seq:
                w.WriteStartArray(); int max = depth <= 1 ? 500_000 : 100_000, n = 0;
                foreach (var c in seq.Children) { if (n++ >= max) break; WriteYamlToJson(w, c, depth + 1, forceStr: forceStr); }
                w.WriteEndArray(); break;
            case YamlMappingNode map: WriteYamlMap(w, map, depth, forceStr || string.Equals(prop, "headers", Ci)); break;
            default: w.WriteNullValue(); break;
        }
    }
    private static void WriteScalarToJson(Utf8JsonWriter w, YamlScalarNode s, string? prop, bool forceStr) {
        if (s.Value is not { } v) { w.WriteNullValue(); return; }
        if (s.Style is ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted or ScalarStyle.Literal or ScalarStyle.Folded ||
            forceStr || (!string.IsNullOrEmpty(prop) && AlwaysStringYamlKeys.Contains(prop))) { w.WriteStringValue(v); return; }
        if (v is "null" or "~" or "") { w.WriteNullValue(); return; }
        if (v.Equals("true", Ci) || v.Equals("false", Ci)) { w.WriteBooleanValue(v.Equals("true", Ci)); return; }
        var ok = !(v.Length > 1 && v[0] == '0' && v[1] != '.');
        if (ok && long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) { w.WriteNumberValue(l); return; }
        if (ok && v.Contains('.') && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) &&
            double.IsFinite(d)) { w.WriteNumberValue(d); return; }
        w.WriteStringValue(v);
    }

    private static Dictionary<string, JsonElement> ToDict(JsonElement obj) =>
        obj.EnumerateObject().ToDictionary(static p => p.Name, static p => p.Value, SC.Ordinal);
    internal static string StripIpv6Brackets(string h) =>
        h.Length >= 4 && h[0] == '[' && h[^1] == ']' && IPAddress.TryParse(h[1..^1], out _) ? h[1..^1] : h;
    internal static string? ScalarStr(JsonElement el) => el.ValueKind switch {
        JsonValueKind.String => el.GetString(), JsonValueKind.Number => el.GetRawText(),
        JsonValueKind.True => "true", JsonValueKind.False => "false", _ => null };
    internal static string JStr(JsonElement o, string k) => o.TryGetProperty(k, out var el) ? ScalarStr(el) ?? "" : "";
    private static JsonElement? JObj(JsonElement o, string k) =>
        o.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.Object ? el : null;
    internal static int? JInt(JsonElement o, string k) => !o.TryGetProperty(k, out var el) ? null
        : el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n) ? n
        : el.ValueKind == JsonValueKind.String && int.TryParse(
            el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : null;
    private static bool? JBool(JsonElement o, string k) => !o.TryGetProperty(k, out var el) ? null
        : el.ValueKind == JsonValueKind.True ? true : el.ValueKind == JsonValueKind.False ? false
        : el.ValueKind == JsonValueKind.String && el.GetString() is { } s
            ? (s.Equals("true", Ci) ? true : s.Equals("false", Ci) ? false : null) : null;
    private static List<string>? JStrList(JsonElement o, string k) => !o.TryGetProperty(k, out var el) ? null
        : el.ValueKind != JsonValueKind.Array ? (ScalarStr(el)?.Trim() is { Length: > 0 } single ? [single] : null)
        : el.EnumerateArray().Select(static x => ScalarStr(x)?.Trim()).Where(static s => !string.IsNullOrEmpty(s))
            .OfType<string>().ToList() is { Count: > 0 } list ? list : null;
    private static List<string> ExtractCleanList(JsonElement el, int maxItems) {
        static string? Clean(JsonElement x) =>
            ScalarStr(x)?.Trim() is { Length: > 0 and <= 1024 } s && s.IndexOfAny(['\r', '\n']) < 0 ? s : null;
        return el.ValueKind == JsonValueKind.Array
            ? el.EnumerateArray().Select(Clean).OfType<string>().Take(maxItems).ToList()
            : Clean(el) is { } single ? [single] : [];
    }
    internal static string NonEmptyOr(string? a, string fb) => !string.IsNullOrWhiteSpace(a) ? a : fb;
    internal static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
