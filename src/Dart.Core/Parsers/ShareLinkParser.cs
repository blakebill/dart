using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Serialization;
using static Dart.Core.Parsers.ClashYamlParser;
using SC = System.StringComparer;

namespace Dart.Core.Parsers;

public static class ShareLinkParser {
    private const StringComparison Ord = StringComparison.Ordinal, Ci = StringComparison.OrdinalIgnoreCase;
    private static readonly SearchValues<char> Base64BodyChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/_-");
    private static readonly SearchValues<char> Base64AnyChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/_=-");
    private static readonly SearchValues<string> ShareSchemes = SearchValues.Create([
        "vmess://", "vless://", "trojan://", "ss://", "ssr://", "hysteria://", "hysteria2://",
        "tuic://", "hy2://", "anytls://", "halo://", "socks://", "socks5://", "socks5h://", "socksh://",
        "wireguard://"
    ], Ci);
    private static readonly JsonElement JsonTrueElement = CreateJsonTrueElement();
    private static JsonElement CreateJsonTrueElement() {
        using var doc = JsonDocument.Parse("true");
        return doc.RootElement.Clone();
    }

    public static string Base64DecodeUtf8(string input) =>
        TryBase64DecodeCore(input.AsSpan(), 0, false, false, out var dec) ? dec : throw new FormatException("Invalid Base64 string.");
    internal static bool TryDecodeCompactBase64(string text, int minLength, out string decoded, bool strictPadding = false) =>
        (decoded = "") != null && !string.IsNullOrWhiteSpace(text)
        && TryBase64DecodeCore(text.AsSpan().TrimStart('\uFEFF'), minLength, strictPadding, true, out decoded);

    private static bool TryBase64DecodeCore(ReadOnlySpan<char> src, int minLen, bool strictPad, bool validate, out string decoded) {
        decoded = "";
        int maxC = src.Length + 4, len = 0;
        char[]? rentC = maxC > 512 ? ArrayPool<char>.Shared.Rent(maxC) : null;
        Span<char> chars = rentC != null ? rentC.AsSpan(0, maxC) : stackalloc char[maxC];
        try {
            foreach (var c in src) if (!char.IsWhiteSpace(c)) chars[len++] = c switch { '-' => '+', '_' => '/', _ => c };
            if (len < minLen) return false;
            if (validate) {
                var check = chars[..len];
                if (strictPad) {
                    var body = len;
                    while (body > 0 && len - body < 2 && check[body - 1] == '=') body--;
                    if (body == 0 || check[..body].ContainsAnyExcept(Base64BodyChars)) return false;
                } else if (check.ContainsAnyExcept(Base64AnyChars)) return false;
            }
            while (len % 4 != 0) chars[len++] = '=';
            var maxB = (len / 4) * 3;
            byte[]? rentB = maxB > 384 ? ArrayPool<byte>.Shared.Rent(maxB) : null;
            Span<byte> bytes = rentB != null ? rentB.AsSpan(0, maxB) : stackalloc byte[maxB];
            try {
                if (!Convert.TryFromBase64Chars(chars[..len], bytes, out var w)) return false;
                decoded = Encoding.UTF8.GetString(bytes[..w]);
                return true;
            } finally { if (rentB != null) ArrayPool<byte>.Shared.Return(rentB); }
        } finally { if (rentC != null) ArrayPool<char>.Shared.Return(rentC); }
    }

    public static bool TryProbablyBase64Decode(string text, out string decoded) {
        if (TryDecodeCompactBase64(text, 8, out var cand) && cand.AsSpan().ContainsAny(ShareSchemes)) { decoded = cand; return true; }
        decoded = "";
        return false;
    }

    public static List<ProxyNode> ParseSubscriptionLinks(string rawText, bool alreadyDecoded = false) =>
        ParseSubscriptionLinksWithDiagnostics(rawText, alreadyDecoded).Nodes;

    public static (List<ProxyNode> Nodes, NodeDropDiagnostics Diagnostics) ParseSubscriptionLinksWithDiagnostics(
        string rawText, bool alreadyDecoded = false) {
        var diag = new NodeDropDiagnostics { Source = "import" };
        if (string.IsNullOrWhiteSpace(rawText)) return ([], diag);
        var clean = rawText.TrimStart('\uFEFF');
        var src = (!alreadyDecoded && TryProbablyBase64Decode(clean, out var dec) ? dec : clean).TrimStart('\uFEFF');
        List<ProxyNode> nodes = [];
        var lineNo = 0;
        foreach (var raw in src.AsSpan().EnumerateLines()) {
            lineNo++;
            if (raw.Trim().TrimStart('\uFEFF') is not { IsEmpty: false } l || l[0] == '#' || l.StartsWith("//", Ord)) continue;
            var line = l.ToString();
            if (TryParseSingleLink(line, out var n, out var reason) && n != null) nodes.Add(n);
            else diag.Record(lineNo, ExtractDiagnosticLabel(line), reason ?? "invalid-entry");
        }
        return (nodes, diag);
    }

    private static bool TryNormalizeHostAndPort(ProxyNode node, out string? failureReason) {
        node.Server = StripBrackets(node.Server.Trim());
        if (string.IsNullOrEmpty(node.Server)) { failureReason = "missing-server"; return false; }
        if (node.Port is < 1 or > 65535) { failureReason = "invalid-port"; return false; }
        failureReason = null;
        return true;
    }

    private static bool TryNormalizeHostAndPort(ProxyNode node) => TryNormalizeHostAndPort(node, out _);

    private static string ExtractDiagnosticLabel(string line) {
        var (_, frag) = SplitFragment(line);
        if (!string.IsNullOrWhiteSpace(frag)) return frag.Trim();
        var sep = line.IndexOf("://", Ord);
        if (sep > 0) {
            var scheme = line[..sep].ToLowerInvariant();
            var rest = line[(sep + 3)..];
            var qIdx = rest.IndexOfAny(['?', '#']);
            if (qIdx >= 0) rest = rest[..qIdx];
            var atIdx = rest.LastIndexOf('@');
            if (atIdx >= 0 && atIdx + 1 < rest.Length) return $"{scheme}://{rest[(atIdx + 1)..]}";
            return $"{scheme}://{(rest.Length > 36 ? rest[..36] + "…" : rest)}";
        }
        return line;
    }

    private static string ClassifyUriCreateFailure(string noHash, int sep) {
        var rest = noHash.AsSpan(sep + 3);
        var endIdx = rest.IndexOfAny('/', '?');
        var auth = endIdx >= 0 ? rest[..endIdx] : rest;
        if (auth.IsEmpty) return "missing-server";
        var atIdx = auth.LastIndexOf('@');
        var hostPort = atIdx >= 0 ? auth[(atIdx + 1)..] : auth;
        if (hostPort.IsEmpty) return "missing-server";
        if (hostPort[0] == '[') {
            var cl = hostPort.IndexOf(']');
            if (cl <= 1) return "invalid-uri";
            if (cl + 1 < hostPort.Length && hostPort[cl + 1] == ':') {
                var portSpan = hostPort[(cl + 2)..];
                if (portSpan.IsEmpty || !int.TryParse(portSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var p)
                    || p is < 1 or > 65535) return "invalid-port";
            }
            return "invalid-uri";
        }
        var colon = hostPort.LastIndexOf(':');
        if (colon == 0) return "missing-server";
        if (colon > 0) {
            var portSpan = hostPort[(colon + 1)..];
            if (portSpan.IsEmpty || !int.TryParse(portSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var p)
                || p is < 1 or > 65535) return "invalid-port";
        }
        return "invalid-uri";
    }

    public static ProxyNode? ParseSingleLink(string rawLink) =>
        TryParseSingleLink(rawLink, out var node, out _) ? node : null;

    public static bool TryParseSingleLink(string rawLink, out ProxyNode? node, out string? failureReason) {
        (node, failureReason) = (null, null);
        if (string.IsNullOrWhiteSpace(rawLink)) { failureReason = "invalid-entry"; return false; }
        var link = rawLink.Trim().TrimStart('\uFEFF');
        var sep = link.IndexOf("://", Ord);
        if (sep <= 0) { failureReason = "invalid-uri"; return false; }
        var scheme = link[..sep].ToLowerInvariant();
        var norm = scheme + link[sep..];
        try {
            string? reason = null;
            var parsed = scheme switch {
                "vmess" => ParseVmess(norm[8..], out reason),
                "ss" => ParseShadowsocks(norm[5..], out reason),
                "vless" or "trojan" or "hysteria2" or "hy2" or "tuic" or "anytls" or "halo" => ParseUriNode(scheme, norm, sep, out reason),
                "socks5" or "socks" or "socks5h" or "socksh" => ParseSocksOrHttpUri(norm, "socks5", out reason),
                _ => SetUnsupportedScheme(scheme, out reason)
            };
            if (parsed == null) { failureReason = reason ?? "invalid-entry"; return false; }
            if (!TryNormalizeHostAndPort(parsed, out reason)) { failureReason = reason ?? "invalid-entry"; return false; }
            node = parsed;
            return true;
        } catch (FormatException) {
            failureReason = "invalid-base64";
            return false;
        } catch (JsonException) {
            failureReason = "invalid-json";
            return false;
        } catch {
            failureReason = "invalid-entry";
            return false;
        }
    }

    private static ProxyNode? SetUnsupportedScheme(string scheme, out string? reason) {
        reason = $"unsupported-scheme:{scheme}";
        return null;
    }

    private static ProxyNode? ParseVmess(string body, out string? failureReason) {
        failureReason = null;
        var (rawPayload, remFb) = SplitFragment(body);
        if (!TryBase64DecodeCore(rawPayload.AsSpan(), 0, false, false, out var decoded)) {
            failureReason = "invalid-base64";
            return null;
        }
        JsonDocument doc;
        try { doc = JsonDocument.Parse(decoded); } catch (JsonException) {
            failureReason = "invalid-json";
            return null;
        }
        using var _ = doc;
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object) { failureReason = "invalid-json"; return null; }
        string add = JStr(r, "add"), net = NonEmptyOr(JStr(r, "net"), "tcp"), host = JStr(r, "host");
        var port = JInt(r, "port") ?? 0;
        if (string.IsNullOrWhiteSpace(add)) { failureReason = "missing-server"; return null; }
        if (port is < 1 or > 65535) { failureReason = "invalid-port"; return null; }
        var isTls = JStr(r, "tls").Equals("tls", Ci) || (r.TryGetProperty("tls", out var te) && te.ValueKind == JsonValueKind.True);
        var n = new ProxyNode {
            Type = "vmess", Server = add, Port = port, Uuid = JStr(r, "id"), AlterId = JInt(r, "aid") ?? 0,
            Cipher = NonEmptyOr(JStr(r, "scy"), "auto"), Network = net,
            DialerProxy = CleanDialer(NonEmptyOr(JStr(r, "dialer-proxy"), JStr(r, "detour"))),
            Name = NonEmptyOr(JStr(r, "ps"), NonEmptyOr(JStr(r, "remark"), NonEmptyOr(remFb, $"{add}:{port}")))
        };
        if (isTls) {
            (n.Tls, n.Servername) = (true, NonEmptyOr(JStr(r, "sni"), host));
            if (SplitCsv(JStr(r, "alpn")) is { Count: > 0 } alpn) n.Alpn = alpn;
        }
        ApplyTransport(n, net, host, JStr(r, "path"), JStr(r, "serviceName"));
        return n;
    }

    private static ProxyNode? ParseUriNode(string scheme, string norm, int sep, out string? failureReason) {
        failureReason = null;
        var (type, link, defPort) = scheme is "hysteria2" or "hy2" ? ("hysteria2", "hysteria2" + norm[sep..], 443)
            : scheme == "halo" ? ("halo", norm, 443) : (scheme, norm, 0);
        var (noHash, frag) = SplitFragment(link);
        if (!Uri.TryCreate(noHash, UriKind.Absolute, out var uri)) {
            failureReason = ClassifyUriCreateFailure(noHash, type.Length);
            return null;
        }
        var server = StripBrackets(uri.Host.Trim());
        if (string.IsNullOrEmpty(server)) { failureReason = "missing-server"; return null; }
        if (uri.Port <= 0 && defPort <= 0) { failureReason = "invalid-port"; return null; }
        var q = string.IsNullOrEmpty(uri.Query) ? new(SC.OrdinalIgnoreCase) : ParseQuery(uri.Query.AsSpan().TrimStart('?'));
        string? Q(string k) => q.GetValueOrDefault(k);
        var port = uri.Port > 0 ? uri.Port : defPort;
        if (port is < 1 or > 65535) { failureReason = "invalid-port"; return null; }
        var n = new ProxyNode {
            Type = type, Name = NonEmptyOr(frag, $"{server}:{port}"), Server = server, Port = port, DialerProxy = CleanQueryDialer(q)
        };
        switch (type) {
            case "vless": {
                    string net = NonEmptyOr(Q("type"), "tcp"), host = Q("host") ?? "";
                    var sec = NonEmptyOr(Q("security"), "none").ToLowerInvariant();
                    (n.Uuid, n.Network, n.Flow) = (SafeUnescape(uri.UserInfo.Split(':')[0]), net, NullIfEmpty(Q("flow")));
                    n.PacketEncoding = ProxyProtocolCatalog.NormalizePacketEncodingValue(
                        FirstQuery(q, "packetEncoding", "packet-encoding", "packet_encoding"));
                    if (sec is "tls" or "xtls" or "reality") {
                        n.Tls = true;
                        ApplyQueryTls(n, q, host, true);
                        if (sec == "reality") {
                            var pbk = (Q("pbk") ?? "").Trim();
                            if (string.IsNullOrEmpty(pbk)) { failureReason = "missing-reality-pbk"; return null; }
                            n.Reality = new() { PublicKey = pbk, ShortId = (Q("sid") ?? "").Trim() };
                        }
                    }
                    ApplyTransport(n, net, host, Q("path") ?? "", Q("serviceName"));
                    break;
                }
            case "trojan": {
                    var net = NonEmptyOr(Q("type"), "tcp");
                    (n.Password, n.Tls, n.Network) = (SafeUnescape(uri.UserInfo), true, net);
                    ApplyQueryTls(n, q, IPAddress.TryParse(server, out _) ? null : server, true);
                    ApplyTransport(n, net, Q("host") ?? "", Q("path") ?? "", Q("serviceName"));
                    break;
                }
            case "hysteria2":
                (n.Password, n.Obfs, n.ObfsPassword) =
                    (NonEmptyOr(SafeUnescape(uri.UserInfo), Q("password") ?? ""), NullIfEmpty(Q("obfs")), NullIfEmpty(Q("obfs-password")));
                ApplyQueryTls(n, q, includePeer: false);
                break;
            case "tuic":
                (n.Uuid, n.Password) = SplitUserPass(uri.UserInfo, true);
                (n.Uuid, n.Password) = (n.Uuid ?? "", n.Password ?? "");
                (n.CongestionControl, n.UdpRelayMode) = (NonEmptyOr(Q("congestion_control"), "bbr"), NonEmptyOr(Q("udp_relay_mode"), "native"));
                ApplyQueryTls(n, q, includePeer: false);
                break;
            case "anytls":
                n.Password = NonEmptyOr(SafeUnescape(uri.UserInfo), Q("password") ?? "");
                ApplyQueryTls(n, q, includeFp: true);
                break;
            case "halo": {
                    n.Password = NonEmptyOr(SafeUnescape(uri.UserInfo), Q("password") ?? "");
                    if (string.IsNullOrEmpty(n.Password)) { failureReason = "missing-halo-password"; return null; }
                    n.Flow = NullIfEmpty((Q("flow") ?? "").Trim().ToLowerInvariant()) switch {
                        "splice" => "halo-splice",
                        "cdn" => "halo-cdn",
                        var f => f
                    } ?? "auto";
                    n.Network = NullIfEmpty((FirstQuery(q, "network", "type", "net") ?? "").Trim().ToLowerInvariant()) switch {
                        "h3" => "quic",
                        var nt => nt
                    } ?? (string.Equals(n.Flow, "halo-cdn", Ci) ? "h2" : "auto");
                    var rawUm = (FirstQuery(q, "udp-relay-mode", "udp_relay_mode", "udp-mode", "udp_mode") ?? "").Trim().ToLowerInvariant();
                    n.UdpRelayMode = rawUm.Length == 0 ? null : ProxyProtocolCatalog.SupportedHaloUdpRelayModes.Contains(rawUm)
                        ? ProxyProtocolCatalog.NormalizeHaloUdpRelayMode(rawUm) : rawUm;
                    ApplyQueryTls(n, q, includeFp: false, includePeer: true);
                    if ((Q("path") ?? "").Trim() is { Length: > 0 } hPath && hPath != "/")
                        n.H2Opts = new() { Path = hPath, Host = SplitCsv(Q("host")) is { Count: > 0 } hh ? hh : null };
                    (n.Obfs, n.ObfsPassword) = (NullIfEmpty((Q("obfs") ?? "").Trim().ToLowerInvariant()),
                        NullIfEmpty(FirstQuery(q, "obfs-password", "obfs_password")));
                    if (int.TryParse(FirstQuery(q, "port-hop-interval", "port_hop_interval"),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out var phi) && phi >= 0) n.PortHopInterval = phi;
                    break;
                }
        }
        return n;
    }

    private static ProxyNode? ParseShadowsocks(string restInput, out string? failureReason) {
        failureReason = null;
        var (beforeHash, name) = SplitFragment(restInput);
        var (rest, query) = SplitQuery(beforeHash);
        string cred, hostPart;
        if (rest.LastIndexOf('@') is > 0 and var atIdx) {
            var plain = SafeUnescape(rest[..atIdx]);
            if (plain.Contains(':')) cred = plain;
            else if (!TryBase64DecodeCore(plain.AsSpan(), 0, false, false, out cred)) {
                failureReason = "invalid-base64";
                return null;
            }
            hostPart = rest[(atIdx + 1)..].TrimEnd('/');
        } else {
            if (!TryBase64DecodeCore(rest.TrimEnd('/').AsSpan(), 0, false, false, out var dec)) {
                failureReason = "invalid-base64";
                return null;
            }
            var decAt = dec.LastIndexOf('@');
            if (decAt <= 0) { failureReason = "invalid-shadowsocks"; return null; }
            cred = dec[..decAt];
            var (decHost, decQuery) = SplitQuery(dec[(decAt + 1)..]);
            if (query.Count == 0) query = decQuery;
            hostPart = decHost;
        }
        var colon = cred.IndexOf(':');
        if (colon <= 0) { failureReason = "invalid-shadowsocks"; return null; }
        if (!TrySplitHostPort(hostPart, out var server, out var port)) {
            failureReason = string.IsNullOrWhiteSpace(hostPart) || hostPart.StartsWith(':') ? "missing-server" : "invalid-port";
            return null;
        }
        if (string.IsNullOrWhiteSpace(server)) { failureReason = "missing-server"; return null; }
        if (port is < 1 or > 65535) { failureReason = "invalid-port"; return null; }
        var node = new ProxyNode {
            Type = "ss", Name = NonEmptyOr(name, $"{server}:{port}"), Server = server, Port = port,
            Cipher = cred[..colon], Password = cred[(colon + 1)..], DialerProxy = CleanQueryDialer(query)
        };
        if (query.TryGetValue("plugin", out var pRaw) && !string.IsNullOrWhiteSpace(pRaw)
            && pRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 } parts) {
            static JsonElement JStrEl(string v) => JsonSerializer.SerializeToElement(v, DartJsonContext.Compact.String);
            Dictionary<string, string> rawOpts = new(SC.OrdinalIgnoreCase);
            HashSet<string> flags = new(SC.OrdinalIgnoreCase);
            for (var i = 1; i < parts.Length; i++) {
                var eq = parts[i].IndexOf('=');
                if (eq == 0) continue;
                if (eq > 0) {
                    var k = parts[i][..eq];
                    rawOpts[k] = parts[i][(eq + 1)..];
                    flags.Remove(k);
                } else {
                    rawOpts[parts[i]] = "true";
                    flags.Add(parts[i]);
                }
            }
            if (parts[0].Equals("obfs", Ci) || parts[0].Equals("simple-obfs", Ci) || parts[0].Equals("obfs-local", Ci)) {
                node.Plugin = "obfs";
                var norm = new Dictionary<string, JsonElement>(SC.Ordinal);
                if (NonEmptyOr(rawOpts.GetValueOrDefault("obfs"), rawOpts.GetValueOrDefault("mode") ?? "") is { Length: > 0 } om)
                    norm["mode"] = JStrEl(om);
                if (NonEmptyOr(rawOpts.GetValueOrDefault("obfs-host"), rawOpts.GetValueOrDefault("host") ?? "") is { Length: > 0 } oh)
                    norm["host"] = JStrEl(oh);
                node.PluginOpts = norm;
            } else {
                (node.Plugin, node.PluginOpts) = (parts[0], rawOpts.ToDictionary(
                    static kv => kv.Key, kv => flags.Contains(kv.Key) ? JsonTrueElement : JStrEl(kv.Value), SC.Ordinal));
            }
        }
        return node;
    }

    private static string? FirstQuery(Dictionary<string, string> q, params ReadOnlySpan<string> keys) {
        foreach (var k in keys) if (q.TryGetValue(k, out var val) && val != null) return val;
        return null;
    }
    private static bool HasTruthyQuery(Dictionary<string, string> q, params ReadOnlySpan<string> keys) {
        foreach (var k in keys) if (IsTruthy(q.GetValueOrDefault(k))) return true;
        return false;
    }

    private static void ApplyQueryTls(
        ProxyNode n, Dictionary<string, string> q, string? fbSni = null, bool includeFp = false, bool includePeer = true) {
        var sni = q.GetValueOrDefault("sni");
        if (string.IsNullOrWhiteSpace(sni) && includePeer) sni = q.GetValueOrDefault("peer");
        n.Servername = NullIfEmpty(StripBrackets((string.IsNullOrWhiteSpace(sni) ? fbSni ?? "" : sni).Trim()));
        if (includeFp) n.ClientFingerprint = NullIfEmpty(q.GetValueOrDefault("fp"));
        if (HasTruthyQuery(q, "allowInsecure", "insecure", "allow_insecure")) n.SkipCertVerify = true;
        if (SplitCsv(q.GetValueOrDefault("alpn")) is { Count: > 0 } alpn) n.Alpn = alpn;
    }

    private static void ApplyTransport(ProxyNode n, string net, string host, string path, string? svc) {
        var p = string.IsNullOrEmpty(path) ? "/" : path;
        switch (net.ToLowerInvariant()) {
            case "ws":
                var hdrs = string.IsNullOrEmpty(host) ? null : new Dictionary<string, string>(SC.Ordinal) { ["Host"] = host };
                n.WsOpts = new() { Path = p, Headers = hdrs };
                break;
            case "h2" or "http": n.H2Opts = new() { Path = p, Host = string.IsNullOrEmpty(host) ? null : [host] }; break;
            case "grpc": n.GrpcOpts = new() { ServiceName = NonEmptyOr(svc, path) }; break;
        }
    }
    private static Dictionary<string, string> ParseQuery(ReadOnlySpan<char> q) {
        var map = new Dictionary<string, string>(SC.OrdinalIgnoreCase);
        foreach (var r in q.Split('&')) {
            if (q[r] is not { IsEmpty: false } p) continue;
            var eq = p.IndexOf('=');
            map[SafeUnescape((eq >= 0 ? p[..eq] : p).ToString())] = eq >= 0 ? SafeUnescape(p[(eq + 1)..].ToString()) : "";
        }
        return map;
    }
    private static bool TrySplitHostPort(string input, out string host, out int port) {
        (host, port) = ("", 0);
        var s = input.AsSpan().Trim().TrimEnd('/');
        if (s.IsEmpty) return false;
        if (s[0] == '[') {
            var cl = s.IndexOf(']');
            if (cl <= 1 || cl + 2 > s.Length || s[cl + 1] != ':') return false;
            host = s[1..cl].ToString();
            return int.TryParse(s[(cl + 2)..], NumberStyles.None, CultureInfo.InvariantCulture, out port);
        }
        var c = s.LastIndexOf(':');
        if (c <= 0) return false;
        host = s[..c].ToString();
        return int.TryParse(s[(c + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port);
    }
    private static string StripBrackets(string h) => h.Length > 2 && h[0] == '[' && h[^1] == ']' ? h[1..^1] : h;
    private static (string Body, string Frag) SplitFragment(string s) =>
        s.IndexOf('#') is >= 0 and var i ? (s[..i], SafeUnescape(s[(i + 1)..])) : (s, "");
    private static (string Head, Dictionary<string, string> Query) SplitQuery(string s) =>
        s.IndexOf('?') is >= 0 and var i ? (s[..i], ParseQuery(s.AsSpan(i + 1))) : (s, new(SC.OrdinalIgnoreCase));
    private static string SafeUnescape(string? s) {
        if (string.IsNullOrEmpty(s)) return "";
        try { return Uri.UnescapeDataString(s); } catch { return s; }
    }
    private static string? CleanDialer(string? s) => s?.Trim() is { Length: > 0 } t && !t.Equals("direct", Ci) ? t : null;
    private static string? CleanQueryDialer(Dictionary<string, string> q) =>
        CleanDialer(FirstQuery(q, "dialer-proxy", "dialer_proxy", "detour"));
    private static bool IsTruthy(string? s) =>
        string.Equals(s, "1", Ord) || string.Equals(s, "true", Ci) || string.Equals(s, "yes", Ci);
    private static List<string> SplitCsv(string? s) => string.IsNullOrWhiteSpace(s) ? []
        : [.. s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static ParsedClashDocument? TryParseYamlBatch(string rawText, string trimmed) {
        static ParsedClashDocument? TryParse(string y) {
            try { return ClashYamlParser.Parse(y) is { Nodes.Count: > 0 } d ? d : null; } catch { return null; }
        }
        if (trimmed.Contains("proxies:", Ci) && TryParse(trimmed) is { } full) return full;
        if (!trimmed.Contains("type:", Ci) || !trimmed.Contains("server:", Ci)) return null;
        var lines = SubscriptionService.NormalizeEditorLineEndings(rawText.TrimStart('\uFEFF', '\r', '\n').TrimEnd()).Split('\n');
        if (lines.Length == 0) return null;
        var first = lines[0].TrimStart();
        if (first.StartsWith('-')) return TryParse("proxies:\n" + string.Join('\n', lines.Select(static l => "  " + l)));
        if (first.StartsWith('{')) return TryParse("proxies:\n  - " + trimmed);
        var ind = lines[0].Length - first.Length;
        var sb = new StringBuilder(rawText.Length + 32).Append("proxies:\n");
        for (var i = 0; i < lines.Length; i++) {
            var l = lines[i];
            var cut = 0;
            while (cut < ind && cut < l.Length && l[cut] == ' ') cut++;
            sb.Append(i == 0 ? "  - " : "    ").Append(l, cut, l.Length - cut).Append('\n');
        }
        return TryParse(sb.ToString());
    }

    public static List<ProxyNode> ParseCustomNodeBatchInput(string rawText, string defaultHostPortProto = "socks5") =>
        ParseCustomNodeBatchInputWithDiagnostics(rawText, defaultHostPortProto).Nodes;

    public static (List<ProxyNode> Nodes, NodeDropDiagnostics Diagnostics) ParseCustomNodeBatchInputWithDiagnostics(
        string rawText, string defaultHostPortProto = "socks5") {
        var diag = new NodeDropDiagnostics { Source = "custom-import" };
        if (string.IsNullOrWhiteSpace(rawText)) return ([], diag);
        var trimmed = rawText.Trim().TrimStart('\uFEFF');
        if (TryParseYamlBatch(rawText, trimmed) is { } yamlDoc) {
            yamlDoc.Diagnostics.Source = "custom-import";
            return (yamlDoc.Nodes, yamlDoc.Diagnostics);
        }
        var src = (TryProbablyBase64Decode(trimmed, out var dec) ? dec : trimmed).TrimStart('\uFEFF');
        var defProto = defaultHostPortProto.Equals("http", Ci) ? "http" : "socks5";
        List<ProxyNode> nodes = [];
        var lineNo = 0;
        foreach (var raw in src.AsSpan().EnumerateLines()) {
            lineNo++;
            var line = raw.Trim().TrimStart('\uFEFF').ToString();
            if (string.IsNullOrEmpty(line) || line[0] == '#' || line.StartsWith("//", Ord)) continue;
            ProxyNode? node;
            string? reason;
            if (line.StartsWith("http://", Ci) || line.StartsWith("https://", Ci)) {
                node = ParseSocksOrHttpUri(line, line.StartsWith("https://", Ci) ? "https" : "http", out reason);
            } else if (line.Contains("://", Ord)) {
                TryParseSingleLink(line, out node, out reason);
            } else {
                node = ParseHostPortShorthand(line, defProto, out reason);
            }
            string? normReason = null;
            if (node != null && TryNormalizeHostAndPort(node, out normReason)) nodes.Add(node);
            else diag.Record(lineNo, ExtractDiagnosticLabel(line), reason ?? normReason ?? "invalid-entry");
        }
        return (nodes, diag);
    }

    private static (string? User, string? Pass) SplitUserPass(string raw, bool unescape = false) =>
        raw.IndexOf(':') is >= 0 and var c
            ? (unescape ? SafeUnescape(raw[..c]) : raw[..c], unescape ? SafeUnescape(raw[(c + 1)..]) : raw[(c + 1)..])
            : (unescape ? SafeUnescape(raw) : raw, null);

    private static ProxyNode? ParseSocksOrHttpUri(string rawUri, string normType, out string? failureReason) {
        failureReason = null;
        var sep = rawUri.IndexOf("://", Ord);
        if (sep <= 0) { failureReason = "invalid-uri"; return null; }
        var (beforeHash, remark) = SplitFragment(rawUri[(sep + 3)..]);
        var (head, q) = SplitQuery(beforeHash);
        var auth = head.TrimEnd('/');
        if (string.IsNullOrEmpty(auth)) { failureReason = "invalid-uri"; return null; }
        string? user = null, pass = null;
        var hostPort = auth;
        if (auth.LastIndexOf('@') is >= 0 and var atIdx) {
            var ui = auth[..atIdx];
            hostPort = auth[(atIdx + 1)..];
            if (ui.Contains(':')) (user, pass) = SplitUserPass(ui, true);
            else if (!string.IsNullOrEmpty(ui))
                (user, pass) = TryBase64DecodeCore(ui.AsSpan(), 0, false, false, out var dec) && dec.Contains(':')
                    ? SplitUserPass(dec) : (SafeUnescape(ui), null);
        }
        if (!TrySplitHostPort(hostPort, out var host, out var port)) {
            failureReason = string.IsNullOrWhiteSpace(hostPort) || hostPort.StartsWith(':') ? "missing-server" : "invalid-port";
            return null;
        }
        if (string.IsNullOrWhiteSpace(host)) { failureReason = "missing-server"; return null; }
        if (port is < 1 or > 65535) { failureReason = "invalid-port"; return null; }
        var isHttps = normType.Equals("https", Ci) || IsTruthy(q.GetValueOrDefault("tls"));
        var finalType = normType is "http" or "https" ? "http" : "socks5";
        var skip = HasTruthyQuery(q, "allowInsecure", "insecure");
        return new() {
            Name = NonEmptyOr(remark.Trim(), $"{(isHttps ? "HTTPS" : finalType.ToUpperInvariant())} {host}:{port}"),
            Type = finalType, Server = StripBrackets(host), Port = port, Username = NullIfEmpty(user), Password = NullIfEmpty(pass),
            Tls = finalType == "http" && isHttps ? true : null, Servername = NullIfEmpty(q.GetValueOrDefault("sni")),
            SkipCertVerify = skip ? true : null, Udp = finalType == "socks5" ? true : null, DialerProxy = CleanQueryDialer(q)
        };
    }

    private static ProxyNode? ParseHostPortShorthand(string line, string defProto, out string? failureReason) {
        failureReason = null;
        if (line.Contains("://", Ord) || line.Any(char.IsControl)) { failureReason = "invalid-entry"; return null; }
        var (rawBody, remark) = SplitFragment(line);
        var body = rawBody.Trim();
        if (string.IsNullOrEmpty(body) || body.Any(char.IsWhiteSpace)) { failureReason = "invalid-entry"; return null; }
        string host;
        int port;
        string? user = null, pass = null;
        if (body.LastIndexOf('@') is > 0 and var atIdx) {
            if (!TrySplitHostPort(body[(atIdx + 1)..], out host, out port)) {
                failureReason = "invalid-port";
                return null;
            }
            (user, pass) = SplitUserPass(body[..atIdx]);
        } else if (body[0] == '[') {
            var cl = body.IndexOf(']');
            if (cl <= 1 || cl + 2 > body.Length || body[cl + 1] != ':') { failureReason = "invalid-entry"; return null; }
            host = body[1..cl];
            var p = body[(cl + 2)..].Split(':', 3);
            if (!int.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out port)) { failureReason = "invalid-port"; return null; }
            if (p.Length >= 2) user = p[1];
            if (p.Length >= 3) pass = p[2];
        } else {
            if (IPAddress.TryParse(body, out _)) { failureReason = "invalid-port"; return null; }
            var p = body.Split(':', 4);
            if (p.Length < 2) { failureReason = "invalid-entry"; return null; }
            if (!int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out port)) { failureReason = "invalid-port"; return null; }
            host = p[0];
            if (p.Length >= 3) user = p[2];
            if (p.Length >= 4) pass = p[3];
        }
        if (string.IsNullOrWhiteSpace(host) || (!host.Contains('.') && !host.Contains(':') && host.All(char.IsAsciiDigit))) {
            failureReason = "missing-server";
            return null;
        }
        if (port is < 1 or > 65535) { failureReason = "invalid-port"; return null; }
        var type = defProto.Equals("http", Ci) ? "http" : "socks5";
        return new() {
            Name = NonEmptyOr(remark.Trim(), $"{type.ToUpperInvariant()} {host}:{port}"), Type = type, Server = host.Trim(),
            Port = port, Username = NullIfEmpty(user), Password = NullIfEmpty(pass), Udp = type == "socks5" ? true : null
        };
    }

    // --- Share Link Export ---
    public static string? BuildShareLink(ProxyNode? node) => TryBuildShareLink(node, out var link) ? link : null;

    public static bool TryBuildShareLink(ProxyNode? n, out string link) {
        link = "";
        if (n == null || !string.IsNullOrEmpty(n.ProviderName)) return false;
        var srv = StripBrackets((n.Server ?? "").Trim());
        if (srv.Length == 0 || n.Port is < 1 or > 65535 || !ProxyProtocolCatalog.IsNodeSupported(n, out _)) return false;
        string t = ProxyProtocolCatalog.NormalizeProxyType(n), net = (n.Network ?? "tcp").Trim().ToLowerInvariant();
        var dp = ProxyProtocolCatalog.ExtractDialerProxy(n);
        List<(string K, string V)> q = [];
        static string Esc(string v) => Uri.EscapeDataString(v);
        static string? Csv(List<string>? l) =>
            l?.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()).ToList() is { Count: > 0 } c
                ? string.Join(',', c) : null;
        void Add(string k, string? v) { if (!string.IsNullOrWhiteSpace(v)) q.Add((k, v.Trim())); }
        void Tls(bool fp = false, bool omitSameSni = true) {
            if (!string.IsNullOrWhiteSpace(n.Servername) && (!omitSameSni || !n.Servername.Trim().Equals(srv, Ci))) Add("sni", n.Servername);
            if (fp) Add("fp", n.ClientFingerprint);
            Add("alpn", Csv(n.Alpn));
            if (n.SkipCertVerify == true) q.Add(("insecure", "1"));
        }
        void Tr() {
            if (net == "ws") {
                if (n.WsOpts?.Path is { Length: > 0 } wp && wp != "/") Add("path", wp);
                if (n.WsOpts?.Headers != null)
                    foreach (var (hk, hv) in n.WsOpts.Headers)
                        if (hk.Equals("Host", Ci)) { Add("host", hv); break; }
            } else if (net == "grpc") {
                Add("serviceName", n.GrpcOpts?.ServiceName);
            } else if (net is "h2" or "http" && n.H2Opts != null) {
                if (n.H2Opts.Path is { Length: > 0 } hp && hp != "/") Add("path", hp);
                Add("host", Csv(n.H2Opts.Host));
            }
        }
        string scheme = t;
        string? ui = null;
        switch (t) {
            case "halo": {
                    if (string.IsNullOrEmpty(n.Password)) return false;
                    ui = Esc(n.Password);
                    var hf = ProxyProtocolCatalog.NormalizeHaloFlow(n.Flow);
                    var hn = ProxyProtocolCatalog.NormalizeHaloNetwork(n.Network, hf);
                    var hu = ProxyProtocolCatalog.ExtractHaloUdpRelayMode(n);
                    Tls(false, true);
                    if (hn != "auto") q.Add(("type", hn));
                    if (hf != "auto" && !(hf == "halo-splice" && hn == "tcp")) q.Add(("flow", hf));
                    if (hu != "auto" && !(hu == "stream" && hn is "h2" or "tcp")) q.Add(("udp-relay-mode", hu));
                    if (n.H2Opts?.Path?.Trim() is { Length: > 0 } hp && hp != "/") { q.Add(("path", hp)); Add("host", Csv(n.H2Opts.Host)); }
                    if (!string.IsNullOrWhiteSpace(n.Obfs) && !string.IsNullOrEmpty(n.ObfsPassword)) {
                        q.Add(("obfs", n.Obfs.Trim().ToLowerInvariant()));
                        q.Add(("obfs-password", n.ObfsPassword));
                    }
                    if (n.PortHopInterval is >= 0 and not 45 and var phi) q.Add(("port-hop-interval", phi.ToString(CultureInfo.InvariantCulture)));
                    break;
                }
            case "vless": {
                    if (string.IsNullOrWhiteSpace(n.Uuid)) return false;
                    ui = Esc(n.Uuid.Trim());
                    var rel = !string.IsNullOrWhiteSpace(n.Reality?.PublicKey);
                    var vTls = rel || n.Tls == true;
                    q.Add(("type", net));
                    q.Add(("security", rel ? "reality" : vTls ? "tls" : "none"));
                    Add("flow", n.Flow);
                    Add("packetEncoding", ProxyProtocolCatalog.NormalizePacketEncodingValue(n.PacketEncoding));
                    if (vTls) {
                        Tls(true, false);
                        if (rel) { Add("pbk", n.Reality!.PublicKey); Add("sid", n.Reality.ShortId); }
                    }
                    Tr();
                    break;
                }
            case "trojan":
                if (string.IsNullOrEmpty(n.Password)) return false;
                ui = Esc(n.Password);
                if (net != "tcp") q.Add(("type", net));
                Tls(true);
                Tr();
                break;
            case "hysteria2" or "anytls":
                if (string.IsNullOrEmpty(n.Password)) return false;
                ui = Esc(n.Password);
                Tls(t == "anytls");
                if (t == "hysteria2" && !string.IsNullOrWhiteSpace(n.Obfs)) {
                    Add("obfs", n.Obfs);
                    if (!string.IsNullOrEmpty(n.ObfsPassword)) q.Add(("obfs-password", n.ObfsPassword));
                }
                break;
            case "tuic":
                if (string.IsNullOrWhiteSpace(n.Uuid)) return false;
                ui = $"{Esc(n.Uuid.Trim())}:{Esc(n.Password ?? "")}";
                Add("congestion_control", n.CongestionControl);
                Add("udp_relay_mode", n.UdpRelayMode);
                Tls();
                break;
            case "ss":
                if (string.IsNullOrWhiteSpace(n.Cipher) || string.IsNullOrEmpty(n.Password)) return false;
                ui = Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"{n.Cipher.Trim()}:{n.Password}"));
                break;
            case "vmess": {
                    if (string.IsNullOrWhiteSpace(n.Uuid)) return false;
                    using var buf = new PooledBufferWriter<byte>(256);
                    using (var w = new Utf8JsonWriter(buf)) {
                        w.WriteStartObject();
                        w.WriteString("v", "2");
                        w.WriteString("ps", n.Name ?? "");
                        w.WriteString("add", srv);
                        w.WriteNumber("port", n.Port);
                        w.WriteString("id", n.Uuid.Trim());
                        w.WriteNumber("aid", n.AlterId ?? 0);
                        w.WriteString("scy", NonEmptyOr(n.Cipher, "auto"));
                        w.WriteString("net", net);
                        if (n.Tls == true) {
                            w.WriteString("tls", "tls");
                            if (!string.IsNullOrWhiteSpace(n.Servername)) w.WriteString("sni", n.Servername.Trim());
                            if (Csv(n.Alpn) is { } a) w.WriteString("alpn", a);
                        }
                        if (net == "ws" && n.WsOpts != null) {
                            w.WriteString("path", n.WsOpts.Path);
                            if (n.WsOpts.Headers?.GetValueOrDefault("Host") is { Length: > 0 } wh) w.WriteString("host", wh);
                        } else if (net == "grpc" && !string.IsNullOrEmpty(n.GrpcOpts?.ServiceName)) {
                            w.WriteString("serviceName", n.GrpcOpts.ServiceName);
                        } else if (net is "h2" or "http" && n.H2Opts != null) {
                            w.WriteString("path", n.H2Opts.Path);
                            if (Csv(n.H2Opts.Host) is { } hh) w.WriteString("host", hh);
                        }
                        if (dp != null) w.WriteString("dialer-proxy", dp);
                        w.WriteEndObject();
                    }
                    link = "vmess://" + Convert.ToBase64String(buf.WrittenSpan);
                    return true;
                }
            case "socks5" or "http":
                if (!string.IsNullOrEmpty(n.Username))
                    ui = !string.IsNullOrEmpty(n.Password) ? $"{Esc(n.Username)}:{Esc(n.Password)}" : Esc(n.Username);
                if (t == "http" && (n.Type.Equals("https", Ci) || n.Tls == true)) { scheme = "https"; Tls(); }
                break;
            default: return false;
        }
        Add("dialer-proxy", dp);
        var sb = new StringBuilder(128).Append(scheme).Append("://");
        if (!string.IsNullOrEmpty(ui)) sb.Append(ui).Append('@');
        if (srv.Contains(':')) sb.Append('[').Append(srv).Append(']');
        else sb.Append(srv);
        sb.Append(':').Append(n.Port.ToString(CultureInfo.InvariantCulture));
        for (var i = 0; i < q.Count; i++) sb.Append(i == 0 ? '?' : '&').Append(Esc(q[i].K)).Append('=').Append(Esc(q[i].V));
        if (!string.IsNullOrWhiteSpace(n.Name)) sb.Append('#').Append(Esc(n.Name.Trim()));
        link = sb.ToString();
        return true;
    }
}
