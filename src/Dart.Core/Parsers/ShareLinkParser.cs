using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Dart.Core.Converter;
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
    private static readonly SearchValues<string> ShareSchemes = SearchValues.Create(
        ["vmess://", "vless://", "trojan://", "ss://", "ssr://", "hysteria://", "hysteria2://",
         "tuic://", "hy2://", "anytls://", "socks://", "socks5://", "socks5h://", "socksh://"], Ci);
    private static readonly JsonElement JsonTrueElement = JsonDocument.Parse("true").RootElement.Clone();

    public static string Base64DecodeUtf8(string input) =>
        TryBase64DecodeCore(input.AsSpan(), 0, false, false, out var dec) ? dec : throw new FormatException("Invalid Base64 string.");
    internal static bool TryDecodeCompactBase64(string text, int minLength, out string decoded, bool strictPadding = false) {
        decoded = "";
        return !string.IsNullOrWhiteSpace(text) &&
               TryBase64DecodeCore(text.AsSpan().TrimStart('\uFEFF'), minLength, strictPadding, true, out decoded);
    }

    private static bool TryBase64DecodeCore(ReadOnlySpan<char> src, int minLen, bool strictPad, bool validate, out string decoded) {
        decoded = ""; int maxC = src.Length + 4, len = 0;
        char[]? rentC = maxC > 512 ? ArrayPool<char>.Shared.Rent(maxC) : null;
        Span<char> chars = rentC != null ? rentC.AsSpan(0, maxC) : stackalloc char[maxC];
        try {
            foreach (var c in src) if (!char.IsWhiteSpace(c)) chars[len++] = c switch { '-' => '+', '_' => '/', _ => c };
            if (len < minLen) return false;
            if (validate) {
                var check = chars[..len];
                if (strictPad) {
                    var body = len; while (body > 0 && len - body < 2 && check[body - 1] == '=') body--;
                    if (body == 0 || check[..body].ContainsAnyExcept(Base64BodyChars)) return false;
                }
                else if (check.ContainsAnyExcept(Base64AnyChars)) return false;
            }
            while (len % 4 != 0) chars[len++] = '=';
            var maxB = (len / 4) * 3;
            byte[]? rentB = maxB > 384 ? ArrayPool<byte>.Shared.Rent(maxB) : null;
            Span<byte> bytes = rentB != null ? rentB.AsSpan(0, maxB) : stackalloc byte[maxB];
            try {
                if (!Convert.TryFromBase64Chars(chars[..len], bytes, out var w)) return false;
                decoded = Encoding.UTF8.GetString(bytes[..w]); return true;
            } finally { if (rentB != null) ArrayPool<byte>.Shared.Return(rentB); }
        } finally { if (rentC != null) ArrayPool<char>.Shared.Return(rentC); }
    }

    public static bool TryProbablyBase64Decode(string text, out string decoded) {
        if (TryDecodeCompactBase64(text, 8, out var cand) && cand.AsSpan().ContainsAny(ShareSchemes)) { decoded = cand; return true; }
        decoded = ""; return false;
    }

    public static List<ProxyNode> ParseSubscriptionLinks(string rawText, bool alreadyDecoded = false) {
        if (string.IsNullOrWhiteSpace(rawText)) return [];
        var clean = rawText.TrimStart('\uFEFF');
        var src = (!alreadyDecoded && TryProbablyBase64Decode(clean, out var dec) ? dec : clean).TrimStart('\uFEFF');
        List<ProxyNode> nodes = [];
        foreach (var raw in src.AsSpan().EnumerateLines())
            if (raw.Trim().TrimStart('\uFEFF') is { IsEmpty: false } l && l[0] != '#' && !l.StartsWith("//", Ord) &&
                ParseSingleLink(l.ToString()) is { } n) nodes.Add(n);
        return nodes;
    }

    public static ProxyNode? ParseSingleLink(string rawLink) {
        if (string.IsNullOrWhiteSpace(rawLink)) return null;
        var link = rawLink.Trim().TrimStart('\uFEFF'); var sep = link.IndexOf("://", Ord); if (sep <= 0) return null;
        var scheme = link[..sep].ToLowerInvariant(); var norm = scheme + link[sep..];
        try {
            var node = scheme switch {
                "vmess" => ParseVmess(norm[8..]), "ss" => ParseShadowsocks(norm[5..]),
                "vless" or "trojan" or "hysteria2" or "hy2" or "tuic" or "anytls" => ParseUriNode(scheme, norm, sep),
                "socks5" or "socks" or "socks5h" => ParseSocksOrHttpUri(norm, "socks5"), _ => null
            };
            if (node == null) return null;
            node.Server = StripBrackets(node.Server.Trim());
            return !string.IsNullOrEmpty(node.Server) && node.Port is >= 1 and <= 65535 ? node : null;
        } catch { return null; }
    }

    private static ProxyNode? ParseVmess(string body) {
        var (rawPayload, remFb) = SplitFragment(body);
        using var doc = JsonDocument.Parse(Base64DecodeUtf8(rawPayload)); var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object) return null;
        string add = JStr(r, "add"), net = NonEmptyOr(JStr(r, "net"), "tcp"), host = JStr(r, "host");
        var port = JInt(r, "port") ?? 0; if (string.IsNullOrWhiteSpace(add) || port is < 1 or > 65535) return null;
        var isTls = JStr(r, "tls").Equals("tls", Ci) || (r.TryGetProperty("tls", out var te) && te.ValueKind == JsonValueKind.True);
        var n = new ProxyNode {
            Type = "vmess", Server = add, Port = port, Uuid = JStr(r, "id"), AlterId = JInt(r, "aid") ?? 0,
            Cipher = NonEmptyOr(JStr(r, "scy"), "auto"), Network = net,
            DialerProxy = CleanDialer(NonEmptyOr(JStr(r, "dialer-proxy"), JStr(r, "detour"))),
            Name = NonEmptyOr(JStr(r, "ps"), NonEmptyOr(JStr(r, "remark"), NonEmptyOr(remFb, $"{add}:{port}")))
        };
        if (isTls) {
            n.Tls = true; n.Servername = NonEmptyOr(JStr(r, "sni"), host);
            if (SplitCsv(JStr(r, "alpn")) is { Count: > 0 } alpn) n.Alpn = alpn;
        }
        ApplyTransport(n, net, host, JStr(r, "path"), JStr(r, "serviceName")); return n;
    }

    private static ProxyNode? ParseUriNode(string scheme, string norm, int sep) {
        var (type, link, defPort) = scheme is "hysteria2" or "hy2" ? ("hysteria2", "hysteria2" + norm[sep..], 443) : (scheme, norm, 0);
        var (noHash, frag) = SplitFragment(link);
        if (!Uri.TryCreate(noHash, UriKind.Absolute, out var uri) || (uri.Port <= 0 && defPort <= 0)) return null;
        var q = string.IsNullOrEmpty(uri.Query) ? new(SC.OrdinalIgnoreCase) : ParseQuery(uri.Query.AsSpan().TrimStart('?'));
        string? Q(string k) => q.GetValueOrDefault(k);
        var server = StripBrackets(uri.Host.Trim()); var port = uri.Port > 0 ? uri.Port : defPort;
        var n = new ProxyNode { Type = type, Name = NonEmptyOr(frag, $"{server}:{port}"), Server = server, Port = port,
            DialerProxy = CleanDialer(Q("dialer-proxy") ?? Q("dialer_proxy") ?? Q("detour")) };
        switch (type) {
            case "vless": {
                string net = NonEmptyOr(Q("type"), "tcp"), host = Q("host") ?? "";
                var sec = NonEmptyOr(Q("security"), "none").ToLowerInvariant();
                n.Uuid = SafeUnescape(uri.UserInfo.Split(':')[0]); n.Network = net; n.Flow = NullIfEmpty(Q("flow"));
                n.PacketEncoding = CoreConfigBuilder.NormalizePacketEncodingValue(
                    Q("packetEncoding") ?? Q("packet-encoding") ?? Q("packet_encoding"));
                if (sec is "tls" or "xtls" or "reality") {
                    n.Tls = true; ApplyQueryTls(n, q, host, true);
                    if (sec == "reality") {
                        var pbk = (Q("pbk") ?? "").Trim(); if (string.IsNullOrEmpty(pbk)) return null;
                        n.Reality = new() { PublicKey = pbk, ShortId = (Q("sid") ?? "").Trim() };
                    }
                }
                ApplyTransport(n, net, host, Q("path") ?? "", Q("serviceName")); break;
            }
            case "trojan": {
                var net = NonEmptyOr(Q("type"), "tcp"); n.Password = SafeUnescape(uri.UserInfo); n.Tls = true; n.Network = net;
                ApplyQueryTls(n, q, IPAddress.TryParse(server, out _) ? null : server, true);
                ApplyTransport(n, net, Q("host") ?? "", Q("path") ?? "", Q("serviceName")); break;
            }
            case "hysteria2":
                n.Password = NonEmptyOr(SafeUnescape(uri.UserInfo), Q("password") ?? "");
                n.Obfs = NullIfEmpty(Q("obfs")); n.ObfsPassword = NullIfEmpty(Q("obfs-password"));
                ApplyQueryTls(n, q, includePeer: false); break;
            case "tuic":
                (n.Uuid, n.Password) = SplitUserPass(uri.UserInfo, true); n.Uuid ??= ""; n.Password ??= "";
                n.CongestionControl = NonEmptyOr(Q("congestion_control"), "bbr");
                n.UdpRelayMode = NonEmptyOr(Q("udp_relay_mode"), "native"); ApplyQueryTls(n, q, includePeer: false); break;
            case "anytls":
                n.Password = NonEmptyOr(SafeUnescape(uri.UserInfo), Q("password") ?? ""); ApplyQueryTls(n, q, includeFp: true); break;
        }
        return n;
    }

    private static ProxyNode? ParseShadowsocks(string restInput) {
        var (beforeHash, name) = SplitFragment(restInput); var (rest, query) = SplitQuery(beforeHash);
        string cred, hostPart;
        if (rest.LastIndexOf('@') is > 0 and var atIdx) {
            var plain = SafeUnescape(rest[..atIdx]);
            cred = plain.Contains(':') ? plain : Base64DecodeUtf8(plain); hostPart = rest[(atIdx + 1)..].TrimEnd('/');
        }
        else {
            var dec = Base64DecodeUtf8(rest.TrimEnd('/')); var decAt = dec.LastIndexOf('@'); if (decAt <= 0) return null;
            cred = dec[..decAt]; var (decHost, decQuery) = SplitQuery(dec[(decAt + 1)..]);
            if (query.Count == 0) query = decQuery; hostPart = decHost;
        }
        var colon = cred.IndexOf(':');
        if (colon <= 0 || !TrySplitHostPort(hostPart, out var server, out var port)) return null;
        var node = new ProxyNode {
            Type = "ss", Name = NonEmptyOr(name, $"{server}:{port}"), Server = server, Port = port,
            Cipher = cred[..colon], Password = cred[(colon + 1)..],
            DialerProxy = CleanDialer(query.GetValueOrDefault("dialer-proxy")
                ?? query.GetValueOrDefault("dialer_proxy") ?? query.GetValueOrDefault("detour"))
        };
        if (query.TryGetValue("plugin", out var pRaw) && !string.IsNullOrWhiteSpace(pRaw) &&
            pRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 } parts) {
            static JsonElement JStrEl(string v) => JsonSerializer.SerializeToElement(v, DartJsonContext.Compact.String);
            Dictionary<string, string> rawOpts = new(SC.OrdinalIgnoreCase); HashSet<string> flags = new(SC.OrdinalIgnoreCase);
            for (var i = 1; i < parts.Length; i++) {
                var eq = parts[i].IndexOf('='); if (eq == 0) continue;
                if (eq > 0) { var k = parts[i][..eq]; rawOpts[k] = parts[i][(eq + 1)..]; flags.Remove(k); }
                else { rawOpts[parts[i]] = "true"; flags.Add(parts[i]); }
            }
            if (parts[0].Equals("obfs", Ci) || parts[0].Equals("simple-obfs", Ci) || parts[0].Equals("obfs-local", Ci)) {
                node.Plugin = "obfs"; var norm = new Dictionary<string, JsonElement>(SC.Ordinal);
                if (NonEmptyOr(rawOpts.GetValueOrDefault("obfs"), rawOpts.GetValueOrDefault("mode") ?? "") is { Length: > 0 } om)
                    norm["mode"] = JStrEl(om);
                if (NonEmptyOr(rawOpts.GetValueOrDefault("obfs-host"), rawOpts.GetValueOrDefault("host") ?? "") is { Length: > 0 } oh)
                    norm["host"] = JStrEl(oh);
                node.PluginOpts = norm;
            }
            else (node.Plugin, node.PluginOpts) = (parts[0], rawOpts.ToDictionary(static kv => kv.Key,
                kv => flags.Contains(kv.Key) ? JsonTrueElement : JStrEl(kv.Value), SC.Ordinal));
        }
        return node;
    }

    private static void ApplyQueryTls(
        ProxyNode n, Dictionary<string, string> q, string? fbSni = null, bool includeFp = false, bool includePeer = true) {
        var sni = q.GetValueOrDefault("sni"); if (string.IsNullOrWhiteSpace(sni) && includePeer) sni = q.GetValueOrDefault("peer");
        n.Servername = NullIfEmpty(StripBrackets((string.IsNullOrWhiteSpace(sni) ? fbSni ?? "" : sni).Trim()));
        if (includeFp) n.ClientFingerprint = NullIfEmpty(q.GetValueOrDefault("fp"));
        if (IsTruthy(q.GetValueOrDefault("allowInsecure")) || IsTruthy(q.GetValueOrDefault("insecure")) ||
            IsTruthy(q.GetValueOrDefault("allow_insecure"))) n.SkipCertVerify = true;
        if (SplitCsv(q.GetValueOrDefault("alpn")) is { Count: > 0 } alpn) n.Alpn = alpn;
    }

    private static void ApplyTransport(ProxyNode n, string net, string host, string path, string? svc) {
        var p = string.IsNullOrEmpty(path) ? "/" : path;
        switch (net.ToLowerInvariant()) {
            case "ws":
                var hdrs = string.IsNullOrEmpty(host) ? null : new Dictionary<string, string>(SC.Ordinal) { ["Host"] = host };
                n.WsOpts = new() { Path = p, Headers = hdrs }; break;
            case "h2" or "http": n.H2Opts = new() { Path = p, Host = string.IsNullOrEmpty(host) ? null : [host] }; break;
            case "grpc": n.GrpcOpts = new() { ServiceName = NonEmptyOr(svc, path) }; break;
        }
    }
    private static Dictionary<string, string> ParseQuery(ReadOnlySpan<char> q) {
        var map = new Dictionary<string, string>(SC.OrdinalIgnoreCase);
        foreach (var r in q.Split('&'))
            if (q[r] is { IsEmpty: false } p) {
                var eq = p.IndexOf('=');
                map[SafeUnescape((eq >= 0 ? p[..eq] : p).ToString())] = eq >= 0 ? SafeUnescape(p[(eq + 1)..].ToString()) : "";
            }
        return map;
    }
    private static bool TrySplitHostPort(string input, out string host, out int port) {
        host = ""; port = 0; var s = input.AsSpan().Trim().TrimEnd('/'); if (s.IsEmpty) return false;
        if (s[0] == '[') {
            var cl = s.IndexOf(']'); if (cl <= 1 || cl + 2 > s.Length || s[cl + 1] != ':') return false;
            host = s[1..cl].ToString(); return int.TryParse(s[(cl + 2)..], NumberStyles.None, CultureInfo.InvariantCulture, out port);
        }
        var c = s.LastIndexOf(':'); if (c <= 0) return false;
        host = s[..c].ToString(); return int.TryParse(s[(c + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port);
    }
    private static string StripBrackets(string h) => h.Length > 2 && h[0] == '[' && h[^1] == ']' ? h[1..^1] : h;
    private static (string Body, string Frag) SplitFragment(string s) =>
        s.IndexOf('#') is >= 0 and var i ? (s[..i], SafeUnescape(s[(i + 1)..])) : (s, "");
    private static (string Head, Dictionary<string, string> Query) SplitQuery(string s) =>
        s.IndexOf('?') is >= 0 and var i ? (s[..i], ParseQuery(s.AsSpan(i + 1))) : (s, new(SC.OrdinalIgnoreCase));
    private static string SafeUnescape(string? s)
        { if (string.IsNullOrEmpty(s)) return ""; try { return Uri.UnescapeDataString(s); } catch { return s; } }
    private static string? CleanDialer(string? s) =>
        s?.Trim() is { Length: > 0 } t && !t.Equals("direct", Ci) ? t : null;
    private static bool IsTruthy(string? s) => string.Equals(s, "1", Ord) || string.Equals(s, "true", Ci);
    private static List<string> SplitCsv(string? s) => string.IsNullOrWhiteSpace(s) ? []
        : [.. s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    public static List<ProxyNode> ParseCustomNodeBatchInput(string rawText, string defaultHostPortProto = "socks5") {
        if (string.IsNullOrWhiteSpace(rawText)) return [];
        var trimmed = rawText.Trim().TrimStart('\uFEFF');
        if (trimmed.Contains("proxies:", Ci))
            try { if (ClashYamlParser.Parse(trimmed) is { Nodes.Count: > 0 } yaml) return yaml.Nodes; } catch { }
        var src = (TryProbablyBase64Decode(trimmed, out var dec) ? dec : trimmed).TrimStart('\uFEFF');
        var defProto = defaultHostPortProto.Equals("http", Ci) ? "http" : "socks5";
        List<ProxyNode> nodes = [];
        foreach (var raw in src.AsSpan().EnumerateLines()) {
            var line = raw.Trim().TrimStart('\uFEFF').ToString();
            if (string.IsNullOrEmpty(line) || line[0] == '#' || line.StartsWith("//", Ord)) continue;
            var node = ParseSingleLink(line) ?? (line.StartsWith("http://", Ci) || line.StartsWith("https://", Ci)
                ? ParseSocksOrHttpUri(line, line.StartsWith("https://", Ci) ? "https" : "http") : null)
                ?? ParseHostPortShorthand(line, defProto);
            if (node == null) continue;
            node.Server = StripBrackets(node.Server.Trim());
            if (!string.IsNullOrEmpty(node.Server) && node.Port is >= 1 and <= 65535) nodes.Add(node);
        }
        return nodes;
    }

    private static (string? User, string? Pass) SplitUserPass(string raw, bool unescape = false) =>
        raw.IndexOf(':') is >= 0 and var c
            ? (unescape ? SafeUnescape(raw[..c]) : raw[..c], unescape ? SafeUnescape(raw[(c + 1)..]) : raw[(c + 1)..])
            : (unescape ? SafeUnescape(raw) : raw, null);

    private static ProxyNode? ParseSocksOrHttpUri(string rawUri, string normType) {
        var sep = rawUri.IndexOf("://", Ord); if (sep <= 0) return null;
        var (beforeHash, remark) = SplitFragment(rawUri[(sep + 3)..]); var (head, q) = SplitQuery(beforeHash);
        var auth = head.TrimEnd('/'); if (string.IsNullOrEmpty(auth)) return null;
        string? user = null, pass = null; var hostPort = auth;
        if (auth.LastIndexOf('@') is >= 0 and var atIdx) {
            var ui = auth[..atIdx]; hostPort = auth[(atIdx + 1)..];
            if (ui.Contains(':')) (user, pass) = SplitUserPass(ui, true);
            else if (!string.IsNullOrEmpty(ui))
                (user, pass) = TryBase64DecodeCore(ui.AsSpan(), 0, false, false, out var dec) && dec.Contains(':')
                    ? SplitUserPass(dec) : (SafeUnescape(ui), null);
        }
        if (!TrySplitHostPort(hostPort, out var host, out var port) || string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
            return null;
        var isHttps = normType.Equals("https", Ci) || IsTruthy(q.GetValueOrDefault("tls"));
        var finalType = normType is "http" or "https" ? "http" : "socks5";
        var skip = IsTruthy(q.GetValueOrDefault("allowInsecure")) || IsTruthy(q.GetValueOrDefault("insecure"));
        return new() {
            Name = NonEmptyOr(remark.Trim(), $"{(isHttps ? "HTTPS" : finalType.ToUpperInvariant())} {host}:{port}"),
            Type = finalType, Server = StripBrackets(host), Port = port, Username = NullIfEmpty(user), Password = NullIfEmpty(pass),
            Tls = finalType == "http" && isHttps ? true : null, Servername = NullIfEmpty(q.GetValueOrDefault("sni")),
            SkipCertVerify = skip ? true : null, Udp = finalType == "socks5" ? true : null,
            DialerProxy = CleanDialer(q.GetValueOrDefault("dialer-proxy")
                ?? q.GetValueOrDefault("dialer_proxy") ?? q.GetValueOrDefault("detour")) };
    }
    private static ProxyNode? ParseHostPortShorthand(string line, string defProto) {
        if (line.Contains("://", Ord) || line.Any(char.IsControl)) return null;
        var (rawBody, remark) = SplitFragment(line); var body = rawBody.Trim();
        if (string.IsNullOrEmpty(body) || body.Any(char.IsWhiteSpace)) return null;
        string host; int port; string? user = null, pass = null;
        if (body.LastIndexOf('@') is > 0 and var atIdx) {
            if (!TrySplitHostPort(body[(atIdx + 1)..], out host, out port)) return null;
            (user, pass) = SplitUserPass(body[..atIdx]);
        }
        else if (body[0] == '[') {
            var cl = body.IndexOf(']'); if (cl <= 1 || cl + 2 > body.Length || body[cl + 1] != ':') return null;
            host = body[1..cl]; var p = body[(cl + 2)..].Split(':', 3);
            if (!int.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out port)) return null;
            if (p.Length >= 2) user = p[1]; if (p.Length >= 3) pass = p[2];
        }
        else {
            if (IPAddress.TryParse(body, out _)) return null;
            var p = body.Split(':', 4);
            if (p.Length < 2 || !int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out port)) return null;
            host = p[0]; if (p.Length >= 3) user = p[2]; if (p.Length >= 4) pass = p[3];
        }
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535 ||
            (!host.Contains('.') && !host.Contains(':') && host.All(char.IsAsciiDigit))) return null;
        var type = defProto.Equals("http", Ci) ? "http" : "socks5";
        return new() {
            Name = NonEmptyOr(remark.Trim(), $"{type.ToUpperInvariant()} {host}:{port}"), Type = type, Server = host.Trim(),
            Port = port, Username = NullIfEmpty(user), Password = NullIfEmpty(pass), Udp = type == "socks5" ? true : null };
    }
}
