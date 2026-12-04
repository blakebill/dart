using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using Dart.Core.Serialization;

namespace Dart.Core.Parsers;

public static partial class ShareLinkParser
{
    [GeneratedRegex(@"^[A-Za-z0-9+/_=-]+$")]
    private static partial Regex Base64CharsRegex();

    [GeneratedRegex(@"^[A-Za-z0-9+/_-]+={0,2}$")]
    private static partial Regex CompactBase64Regex();

    [GeneratedRegex(@"(vmess|vless|trojan|ss|ssr|hysteria2?|tuic|hy2|anytls|socks5?h?)://", RegexOptions.IgnoreCase)]
    private static partial Regex ShareSchemeRegex();

    public static string Base64DecodeUtf8(string input)
    {
        var cleaned = new StringBuilder(input.Length + 4);
        foreach (var c in input)
        {
            if (char.IsWhiteSpace(c)) continue;
            cleaned.Append(c switch { '-' => '+', '_' => '/', _ => c });
        }
        while (cleaned.Length % 4 != 0) cleaned.Append('=');
        return Encoding.UTF8.GetString(Convert.FromBase64String(cleaned.ToString()));
    }

    internal static bool TryDecodeCompactBase64(string text, int minLength, out string decoded, bool strictPadding = false)
    {
        decoded = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var compact = string.Concat(text.Where(static c => !char.IsWhiteSpace(c)));
        if (compact.Length < minLength || !(strictPadding ? CompactBase64Regex() : Base64CharsRegex()).IsMatch(compact))
            return false;
        try { decoded = Base64DecodeUtf8(compact); return true; }
        catch { return false; }
    }

    public static bool TryProbablyBase64Decode(string text, out string decoded)
    {
        if (TryDecodeCompactBase64(text, minLength: 8, out var candidate) && ShareSchemeRegex().IsMatch(candidate))
        {
            decoded = candidate;
            return true;
        }
        decoded = "";
        return false;
    }

    public static List<ProxyNode> ParseSubscriptionLinks(string rawText, bool alreadyDecoded = false)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return [];
        var source = !alreadyDecoded && TryProbablyBase64Decode(rawText, out var decoded) ? decoded : rawText;

        var nodes = new List<ProxyNode>();
        foreach (var rawLine in source.AsSpan().EnumerateLines())
        {
            var line = rawLine.Trim();
            if (line.IsEmpty || line[0] == '#' || line.StartsWith("//", StringComparison.Ordinal)) continue;
            if (ParseSingleLink(line.ToString()) is { } node) nodes.Add(node);
        }
        return nodes;
    }

    public static ProxyNode? ParseSingleLink(string rawLink)
    {
        if (string.IsNullOrWhiteSpace(rawLink)) return null;
        var link = rawLink.Trim();
        var schemeSep = link.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep <= 0) return null;

        var scheme = link[..schemeSep].ToLowerInvariant();
        var normalizedLink = scheme + link[schemeSep..];
        try
        {
            var node = scheme switch
            {
                "vmess" => ParseVmess(normalizedLink[8..]),
                "vless" => ParseVless(normalizedLink),
                "trojan" => ParseTrojan(normalizedLink),
                "ss" => ParseShadowsocks(normalizedLink[5..]),
                "hysteria2" or "hy2" => ParseHysteria2("hysteria2" + normalizedLink[schemeSep..]),
                "tuic" => ParseTuic(normalizedLink),
                "anytls" => ParseAnyTls(normalizedLink),
                "socks5" or "socks" or "socks5h" => ParseSocksOrHttpUri(normalizedLink, "socks5"),
                _ => null
            };
            if (node == null) return null;
            node.Server = StripIpv6Brackets(node.Server.Trim());
            return !string.IsNullOrEmpty(node.Server) && node.Port is >= 1 and <= 65535 ? node : null;
        }
        catch { return null; }
    }

    private static string StripIpv6Brackets(string host) =>
        host.StartsWith('[') && host.EndsWith(']') && host.Length > 2 ? host[1..^1] : host;

    private static bool TryCreateUriNode(string link, string type, out ProxyNode node, out Uri uri, out Dictionary<string, string> query)
    {
        if (!TryParseStandardUri(link, out uri, out query, out var fragment))
        {
            node = null!;
            return false;
        }
        var server = StripIpv6Brackets(uri.Host.Trim());
        var port = uri.Port;
        node = new ProxyNode { Type = type, Name = NonEmptyOr(fragment, $"{server}:{port}"), Server = server, Port = port };
        return true;
    }

    private static ProxyNode? ParseVmess(string body)
    {
        var hashIdx = body.IndexOf('#');
        var rawPayload = hashIdx >= 0 ? body[..hashIdx] : body;
        var remarkFallback = hashIdx >= 0 ? SafeUnescape(body[(hashIdx + 1)..]) : "";
        using var doc = JsonDocument.Parse(Base64DecodeUtf8(rawPayload));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        var add = GetJsonStr(root, "add");
        var port = GetJsonInt(root, "port");
        if (string.IsNullOrWhiteSpace(add) || port is < 1 or > 65535) return null;

        var network = NonEmptyOr(GetJsonStr(root, "net"), "tcp");
        var isTls = string.Equals(GetJsonStr(root, "tls"), "tls", StringComparison.OrdinalIgnoreCase) ||
                    (root.TryGetProperty("tls", out var tlsEl) && tlsEl.ValueKind == JsonValueKind.True);
        var host = GetJsonStr(root, "host");

        var node = new ProxyNode
        {
            Type = "vmess",
            Name = NonEmptyOr(GetJsonStr(root, "ps"), NonEmptyOr(GetJsonStr(root, "remark"), NonEmptyOr(remarkFallback, $"{add}:{port}"))),
            Server = add,
            Port = port,
            Uuid = GetJsonStr(root, "id"),
            AlterId = GetJsonInt(root, "aid"),
            Cipher = NonEmptyOr(GetJsonStr(root, "scy"), "auto"),
            Network = network
        };
        if (isTls)
        {
            node.Tls = true;
            node.Servername = NonEmptyOr(GetJsonStr(root, "sni"), host);
            var alpn = SplitCsv(GetJsonStr(root, "alpn"));
            if (alpn.Count > 0) node.Alpn = alpn;
        }
        ApplyTransport(node, network, host, GetJsonStr(root, "path"), GetJsonStr(root, "serviceName"));
        return node;
    }

    private static ProxyNode? ParseVless(string link)
    {
        if (!TryCreateUriNode(link, "vless", out var node, out var uri, out var query)) return null;
        var network = NonEmptyOr(query.GetValueOrDefault("type"), "tcp");
        var security = NonEmptyOr(query.GetValueOrDefault("security"), "none").ToLowerInvariant();
        var host = query.GetValueOrDefault("host") ?? "";

        node.Uuid = SafeUnescape(uri.UserInfo.Split(':')[0]);
        node.Network = network;
        node.Flow = NullIfEmpty(query.GetValueOrDefault("flow"));
        if (security is "tls" or "xtls" or "reality")
        {
            node.Tls = true;
            ApplyQueryTlsCommon(node, query, fallbackSni: host, includeFp: true);
            if (security == "reality")
                node.Reality = new RealityOptions { PublicKey = query.GetValueOrDefault("pbk") ?? "", ShortId = query.GetValueOrDefault("sid") ?? "" };
        }
        ApplyTransport(node, network, host, query.GetValueOrDefault("path") ?? "", query.GetValueOrDefault("serviceName"));
        return node;
    }

    private static ProxyNode? ParseTrojan(string link)
    {
        if (!TryCreateUriNode(link, "trojan", out var node, out var uri, out var query)) return null;
        var network = NonEmptyOr(query.GetValueOrDefault("type"), "tcp");
        node.Password = SafeUnescape(uri.UserInfo);
        node.Tls = true;
        node.Network = network;
        ApplyQueryTlsCommon(node, query, fallbackSni: IPAddress.TryParse(node.Server, out _) ? null : node.Server, includeFp: true);
        ApplyTransport(node, network, query.GetValueOrDefault("host") ?? "", query.GetValueOrDefault("path") ?? "", query.GetValueOrDefault("serviceName"));
        return node;
    }

    private static ProxyNode? ParseShadowsocks(string restInput)
    {
        var rest = restInput;
        var name = "";
        var hashIdx = rest.IndexOf('#');
        if (hashIdx >= 0) { name = SafeUnescape(rest[(hashIdx + 1)..]); rest = rest[..hashIdx]; }

        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var qIdx = rest.IndexOf('?');
        if (qIdx >= 0) { query = ParseQueryString(rest.AsSpan(qIdx + 1)); rest = rest[..qIdx]; }

        string cred, hostPart;
        var atIdx = rest.LastIndexOf('@');
        if (atIdx > 0)
        {
            var plain = SafeUnescape(rest[..atIdx]);
            cred = plain.Contains(':') ? plain : Base64DecodeUtf8(plain);
            hostPart = rest[(atIdx + 1)..].TrimEnd('/');
        }
        else
        {
            var decoded = Base64DecodeUtf8(rest.TrimEnd('/'));
            var decAt = decoded.LastIndexOf('@');
            if (decAt <= 0) return null;
            cred = decoded[..decAt];
            hostPart = decoded[(decAt + 1)..];
        }

        var colon = cred.IndexOf(':');
        if (colon <= 0 || !TrySplitHostPort(hostPart, out var server, out var port)) return null;

        var node = new ProxyNode
        {
            Type = "ss",
            Name = NonEmptyOr(name, $"{server}:{port}"),
            Server = server,
            Port = port,
            Cipher = cred[..colon],
            Password = cred[(colon + 1)..]
        };

        if (query.TryGetValue("plugin", out var pluginRaw) && !string.IsNullOrWhiteSpace(pluginRaw))
        {
            var parts = pluginRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length > 0)
            {
                var pluginName = parts[0];
                var rawOpts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 1; i < parts.Length; i++)
                {
                    var eq = parts[i].IndexOf('=');
                    rawOpts[eq > 0 ? parts[i][..eq] : parts[i]] = eq > 0 ? parts[i][(eq + 1)..] : "true";
                }

                if (pluginName.Equals("obfs", StringComparison.OrdinalIgnoreCase) ||
                    pluginName.Equals("simple-obfs", StringComparison.OrdinalIgnoreCase) ||
                    pluginName.Equals("obfs-local", StringComparison.OrdinalIgnoreCase))
                {
                    node.Plugin = "obfs";
                    var normOpts = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    var mode = NonEmptyOr(rawOpts.GetValueOrDefault("obfs"), rawOpts.GetValueOrDefault("mode") ?? "");
                    var obfsHost = NonEmptyOr(rawOpts.GetValueOrDefault("obfs-host"), rawOpts.GetValueOrDefault("host") ?? "");
                    if (!string.IsNullOrEmpty(mode)) normOpts["mode"] = JsonSerializer.SerializeToElement(mode, DartJsonContext.Compact.String);
                    if (!string.IsNullOrEmpty(obfsHost)) normOpts["host"] = JsonSerializer.SerializeToElement(obfsHost, DartJsonContext.Compact.String);
                    node.PluginOpts = normOpts;
                }
                else
                {
                    node.Plugin = pluginName;
                    node.PluginOpts = rawOpts.ToDictionary(static kv => kv.Key, static kv => JsonSerializer.SerializeToElement(kv.Value, DartJsonContext.Compact.String), StringComparer.Ordinal);
                }
            }
        }
        return node;
    }

    private static ProxyNode? ParseHysteria2(string link)
    {
        if (!TryCreateUriNode(link, "hysteria2", out var node, out var uri, out var query)) return null;
        node.Password = NonEmptyOr(SafeUnescape(uri.UserInfo), query.GetValueOrDefault("password") ?? "");
        node.Obfs = NullIfEmpty(query.GetValueOrDefault("obfs"));
        node.ObfsPassword = NullIfEmpty(query.GetValueOrDefault("obfs-password"));
        ApplyQueryTlsCommon(node, query, includePeer: false);
        return node;
    }

    private static ProxyNode? ParseTuic(string link)
    {
        if (!TryCreateUriNode(link, "tuic", out var node, out var uri, out var query)) return null;
        var colon = uri.UserInfo.IndexOf(':');
        node.Uuid = colon >= 0 ? SafeUnescape(uri.UserInfo[..colon]) : SafeUnescape(uri.UserInfo);
        node.Password = colon >= 0 ? SafeUnescape(uri.UserInfo[(colon + 1)..]) : "";
        node.CongestionControl = NonEmptyOr(query.GetValueOrDefault("congestion_control"), "bbr");
        node.UdpRelayMode = NonEmptyOr(query.GetValueOrDefault("udp_relay_mode"), "native");
        ApplyQueryTlsCommon(node, query, includePeer: false);
        return node;
    }

    private static ProxyNode? ParseAnyTls(string link)
    {
        if (!TryCreateUriNode(link, "anytls", out var node, out var uri, out var query)) return null;
        node.Password = NonEmptyOr(SafeUnescape(uri.UserInfo), query.GetValueOrDefault("password") ?? "");
        ApplyQueryTlsCommon(node, query, includeFp: true);
        return node;
    }

    private static void ApplyQueryTlsCommon(ProxyNode node, Dictionary<string, string> query, string? fallbackSni = null, bool includeFp = false, bool includePeer = true)
    {
        var rawSni = query.GetValueOrDefault("sni");
        if (string.IsNullOrWhiteSpace(rawSni) && includePeer) rawSni = query.GetValueOrDefault("peer");
        if (string.IsNullOrWhiteSpace(rawSni)) rawSni = fallbackSni;
        node.Servername = NullIfEmpty(StripIpv6Brackets((rawSni ?? "").Trim()));
        if (includeFp) node.ClientFingerprint = NullIfEmpty(query.GetValueOrDefault("fp"));
        if (IsTruthy(query.GetValueOrDefault("allowInsecure")) || IsTruthy(query.GetValueOrDefault("insecure")) || IsTruthy(query.GetValueOrDefault("allow_insecure")))
            node.SkipCertVerify = true;
        var alpn = SplitCsv(query.GetValueOrDefault("alpn"));
        if (alpn.Count > 0) node.Alpn = alpn;
    }

    private static void ApplyTransport(ProxyNode node, string network, string host, string path, string? serviceName)
    {
        switch (network.ToLowerInvariant())
        {
            case "ws":
                node.WsOpts = new WsOptions
                {
                    Path = string.IsNullOrEmpty(path) ? "/" : path,
                    Headers = string.IsNullOrEmpty(host) ? null : new Dictionary<string, string>(StringComparer.Ordinal) { ["Host"] = host }
                };
                break;
            case "h2" or "http":
                node.H2Opts = new H2Options { Path = string.IsNullOrEmpty(path) ? "/" : path, Host = string.IsNullOrEmpty(host) ? null : [host] };
                break;
            case "grpc":
                node.GrpcOpts = new GrpcOptions { ServiceName = NonEmptyOr(serviceName, path) };
                break;
        }
    }

    private static bool TryParseStandardUri(string link, out Uri uri, out Dictionary<string, string> query, out string fragment)
    {
        uri = null!;
        query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        fragment = "";

        var hashIdx = link.IndexOf('#');
        var withoutHash = hashIdx >= 0 ? link[..hashIdx] : link;
        if (hashIdx >= 0) fragment = SafeUnescape(link[(hashIdx + 1)..]);
        if (!Uri.TryCreate(withoutHash, UriKind.Absolute, out var parsed) || parsed.Port <= 0) return false;

        uri = parsed;
        if (!string.IsNullOrEmpty(parsed.Query)) query = ParseQueryString(parsed.Query.AsSpan().TrimStart('?'));
        return true;
    }

    private static Dictionary<string, string> ParseQueryString(ReadOnlySpan<char> rawQuery)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (rawQuery.IsEmpty) return map;
        foreach (var range in rawQuery.Split('&'))
        {
            var part = rawQuery[range];
            if (part.IsEmpty) continue;
            var eq = part.IndexOf('=');
            map[SafeUnescape((eq >= 0 ? part[..eq] : part).ToString())] = eq >= 0 ? SafeUnescape(part[(eq + 1)..].ToString()) : "";
        }
        return map;
    }

    private static bool TrySplitHostPort(string input, out string host, out int port)
    {
        host = "";
        port = 0;
        var s = input.AsSpan().Trim().TrimEnd('/');
        if (s.IsEmpty) return false;
        if (s[0] == '[')
        {
            var close = s.IndexOf(']');
            if (close <= 1 || close + 2 > s.Length || s[close + 1] != ':') return false;
            host = s[1..close].ToString();
            return int.TryParse(s[(close + 2)..], NumberStyles.None, CultureInfo.InvariantCulture, out port);
        }
        var colon = s.LastIndexOf(':');
        if (colon <= 0) return false;
        host = s[..colon].ToString();
        return int.TryParse(s[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port);
    }

    private static string SafeUnescape(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        try { return Uri.UnescapeDataString(s); }
        catch { return s; }
    }

    private static List<string> SplitCsv(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return [];
        var span = s.AsSpan();
        var list = new List<string>();
        foreach (var range in span.Split(','))
            if (span[range].Trim() is { IsEmpty: false } item) list.Add(item.ToString());
        return list;
    }

    private static string GetJsonStr(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) ? el.ValueKind switch
        {
            JsonValueKind.String => el.GetString() ?? "",
            JsonValueKind.Number => el.GetRawText(),
            _ => ""
        } : "";

    private static int GetJsonInt(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n)) return n;
        return el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
    }

    private static bool IsTruthy(string? s) =>
        string.Equals(s, "1", StringComparison.Ordinal) || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);

    public static List<ProxyNode> ParseCustomNodeBatchInput(string rawText, string defaultHostPortProto = "socks5")
    {
        if (string.IsNullOrWhiteSpace(rawText)) return [];
        var trimmed = rawText.Trim();

        if (trimmed.Contains("proxies:", StringComparison.OrdinalIgnoreCase))
        {
            try { var yaml = ClashYamlParser.Parse(trimmed); if (yaml.Nodes.Count > 0) return yaml.Nodes; } catch { }
        }

        var source = TryProbablyBase64Decode(trimmed, out var decoded) ? decoded : trimmed;
        var normDefault = string.Equals(defaultHostPortProto, "http", StringComparison.OrdinalIgnoreCase) ? "http" : "socks5";
        var nodes = new List<ProxyNode>();

        foreach (var rawLine in source.AsSpan().EnumerateLines())
        {
            var line = rawLine.Trim().ToString();
            if (string.IsNullOrEmpty(line) || line[0] == '#' || line.StartsWith("//", StringComparison.Ordinal)) continue;

            var node = ParseSingleLink(line);
            if (node == null && (line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || line.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                node = ParseSocksOrHttpUri(line, line.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "https" : "http");
            node ??= ParseHostPortShorthand(line, normDefault);

            if (node == null) continue;
            node.Server = StripIpv6Brackets(node.Server.Trim());
            if (!string.IsNullOrEmpty(node.Server) && node.Port is >= 1 and <= 65535) nodes.Add(node);
        }
        return nodes;
    }

    private static (string? User, string? Pass) SplitUserPass(string raw, bool unescape = false)
    {
        var c = raw.IndexOf(':');
        return c >= 0
            ? (unescape ? SafeUnescape(raw[..c]) : raw[..c], unescape ? SafeUnescape(raw[(c + 1)..]) : raw[(c + 1)..])
            : (unescape ? SafeUnescape(raw) : raw, null);
    }

    private static ProxyNode? ParseSocksOrHttpUri(string rawUri, string normalizedType)
    {
        var schemeSep = rawUri.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep <= 0) return null;
        var rest = rawUri[(schemeSep + 3)..];

        var hashIdx = rest.IndexOf('#');
        var remark = hashIdx >= 0 ? SafeUnescape(rest[(hashIdx + 1)..]).Trim() : "";
        var beforeHash = hashIdx >= 0 ? rest[..hashIdx] : rest;
        var queryIdx = beforeHash.IndexOf('?');
        var queryStr = queryIdx >= 0 ? beforeHash[(queryIdx + 1)..] : "";
        var authority = (queryIdx >= 0 ? beforeHash[..queryIdx] : beforeHash).TrimEnd('/');
        if (string.IsNullOrEmpty(authority)) return null;

        string? user = null, pass = null;
        var hostPort = authority;
        var atIdx = authority.LastIndexOf('@');
        if (atIdx >= 0)
        {
            var userInfo = authority[..atIdx];
            hostPort = authority[(atIdx + 1)..];
            if (userInfo.Contains(':'))
                (user, pass) = SplitUserPass(userInfo, unescape: true);
            else if (!string.IsNullOrEmpty(userInfo))
            {
                // Support base64-encoded user:pass (used by v2rayN / Shadowrocket socks:// links)
                try
                {
                    var decoded = Base64DecodeUtf8(userInfo);
                    (user, pass) = decoded.Contains(':') ? SplitUserPass(decoded) : (SafeUnescape(userInfo), null);
                }
                catch { user = SafeUnescape(userInfo); }
            }
        }

        if (!TrySplitHostPort(hostPort, out var host, out var port) || string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
            return null;

        var query = ParseQueryString(queryStr.AsSpan());
        var isHttps = string.Equals(normalizedType, "https", StringComparison.OrdinalIgnoreCase) || IsTruthy(query.GetValueOrDefault("tls"));
        var finalType = normalizedType is "http" or "https" ? "http" : "socks5";
        return new ProxyNode
        {
            Name = NonEmptyOr(remark, $"{(isHttps ? "HTTPS" : finalType.ToUpperInvariant())} {host}:{port}"),
            Type = finalType,
            Server = StripIpv6Brackets(host),
            Port = port,
            Username = NullIfEmpty(user),
            Password = NullIfEmpty(pass),
            Tls = finalType == "http" && isHttps ? true : null,
            Servername = NullIfEmpty(query.GetValueOrDefault("sni")),
            SkipCertVerify = IsTruthy(query.GetValueOrDefault("allowInsecure")) || IsTruthy(query.GetValueOrDefault("insecure")) ? true : null,
            Udp = finalType == "socks5" ? true : null
        };
    }

    private static ProxyNode? ParseHostPortShorthand(string line, string defaultProto)
    {
        if (line.Contains("://", StringComparison.Ordinal) || line.Any(char.IsControl)) return null;

        var hashIdx = line.IndexOf('#');
        var remark = hashIdx >= 0 ? SafeUnescape(line[(hashIdx + 1)..]).Trim() : "";
        var body = (hashIdx >= 0 ? line[..hashIdx] : line).Trim();
        if (string.IsNullOrEmpty(body) || body.Any(char.IsWhiteSpace)) return null;

        string host;
        int port;
        string? user = null, pass = null;

        var atIdx = body.LastIndexOf('@');
        if (atIdx > 0)
        {
            if (!TrySplitHostPort(body[(atIdx + 1)..], out host, out port)) return null;
            (user, pass) = SplitUserPass(body[..atIdx]);
        }
        else if (body[0] == '[')
        {
            var close = body.IndexOf(']');
            if (close <= 1 || close + 2 > body.Length || body[close + 1] != ':') return null;
            host = body[1..close];
            var parts = body[(close + 2)..].Split(':', 3);
            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out port)) return null;
            if (parts.Length >= 2) user = parts[1];
            if (parts.Length >= 3) pass = parts[2];
        }
        else
        {
            var parts = body.Split(':', 4);
            if (parts.Length < 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out port)) return null;
            host = parts[0];
            if (parts.Length >= 3) user = parts[2];
            if (parts.Length >= 4) pass = parts[3];
        }

        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535) return null;
        var type = string.Equals(defaultProto, "http", StringComparison.OrdinalIgnoreCase) ? "http" : "socks5";
        return new ProxyNode
        {
            Name = NonEmptyOr(remark, $"{type.ToUpperInvariant()} {host}:{port}"),
            Type = type,
            Server = host.Trim(),
            Port = port,
            Username = NullIfEmpty(user),
            Password = NullIfEmpty(pass),
            Udp = type == "socks5" ? true : null
        };
    }

    private static string NonEmptyOr(string? a, string fallback) => !string.IsNullOrWhiteSpace(a) ? a : fallback;
    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
