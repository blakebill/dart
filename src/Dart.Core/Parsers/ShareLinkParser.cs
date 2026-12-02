using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dart.Core.Models;

namespace Dart.Core.Parsers;

public static partial class ShareLinkParser
{
    [GeneratedRegex(@"^[A-Za-z0-9+/_=-]+$")]
    private static partial Regex Base64CharsRegex();

    [GeneratedRegex(@"(vmess|vless|trojan|ss|ssr|hysteria2?|tuic|hy2|anytls)://", RegexOptions.IgnoreCase)]
    private static partial Regex ShareSchemeRegex();

    public static string Base64DecodeUtf8(string input)
    {
        var cleaned = new StringBuilder(input.Length + 4);
        foreach (var c in input)
        {
            if (char.IsWhiteSpace(c)) continue;
            cleaned.Append(c switch { '-' => '+', '_' => '/', _ => c });
        }
        while (cleaned.Length % 4 != 0)
            cleaned.Append('=');

        var bytes = Convert.FromBase64String(cleaned.ToString());
        return Encoding.UTF8.GetString(bytes);
    }

    public static bool TryProbablyBase64Decode(string text, out string decoded)
    {
        decoded = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var compact = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        if (compact.Length < 8 || !Base64CharsRegex().IsMatch(compact))
            return false;
        try
        {
            var candidate = Base64DecodeUtf8(compact);
            if (ShareSchemeRegex().IsMatch(candidate))
            {
                decoded = candidate;
                return true;
            }
        }
        catch
        {
            // Not valid base64
        }
        return false;
    }

    public static List<ProxyNode> ParseSubscriptionLinks(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return [];
        var source = TryProbablyBase64Decode(rawText, out var decoded) ? decoded : rawText;

        var nodes = new List<ProxyNode>();
        foreach (var rawLine in source.AsSpan().EnumerateLines())
        {
            var line = rawLine.Trim();
            if (line.IsEmpty || line[0] == '#' || line.StartsWith("//", StringComparison.Ordinal))
                continue;

            var node = ParseSingleLink(line.ToString());
            if (node != null)
                nodes.Add(node);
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
                _ => null
            };

            if (node == null) return null;
            node.Server = StripIpv6Brackets(node.Server.Trim());
            if (string.IsNullOrEmpty(node.Server) || node.Port is < 1 or > 65535)
                return null;
            return node;
        }
        catch
        {
            return null;
        }
    }

    private static string StripIpv6Brackets(string host) =>
        host.StartsWith('[') && host.EndsWith(']') && host.Length > 2 ? host[1..^1] : host;

    private static ProxyNode? ParseVmess(string body)
    {
        var hashIdx = body.IndexOf('#');
        var rawPayload = hashIdx >= 0 ? body[..hashIdx] : body;
        var remarkFallback = hashIdx >= 0 ? SafeUnescape(body[(hashIdx + 1)..]) : "";
        var json = Base64DecodeUtf8(rawPayload);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        var add = GetJsonStr(root, "add");
        var port = GetJsonInt(root, "port");
        if (string.IsNullOrWhiteSpace(add) || port is < 1 or > 65535) return null;

        var name = NonEmptyOr(GetJsonStr(root, "ps"), NonEmptyOr(GetJsonStr(root, "remark"), NonEmptyOr(remarkFallback, $"{add}:{port}")));
        var network = NonEmptyOr(GetJsonStr(root, "net"), "tcp");
        var tlsRaw = GetJsonStr(root, "tls");
        var isTls = string.Equals(tlsRaw, "tls", StringComparison.OrdinalIgnoreCase) ||
                    (root.TryGetProperty("tls", out var tlsEl) && tlsEl.ValueKind == JsonValueKind.True);
        var host = GetJsonStr(root, "host");
        var path = GetJsonStr(root, "path");

        var node = new ProxyNode
        {
            Type = "vmess",
            Name = name,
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

        ApplyTransport(node, network, host, path, GetJsonStr(root, "serviceName"));
        return node;
    }

    private static ProxyNode? ParseVless(string link)
    {
        if (!TryParseStandardUri(link, out var uri, out var query, out var fragment)) return null;
        var port = uri.Port;
        var server = uri.Host;
        var name = NonEmptyOr(fragment, $"{server}:{port}");
        var uuid = SafeUnescape(uri.UserInfo.Split(':')[0]);
        var network = NonEmptyOr(query.GetValueOrDefault("type"), "tcp");
        var security = NonEmptyOr(query.GetValueOrDefault("security"), "none").ToLowerInvariant();
        var host = query.GetValueOrDefault("host") ?? "";
        var path = query.GetValueOrDefault("path") ?? "";

        var node = new ProxyNode
        {
            Type = "vless",
            Name = name,
            Server = server,
            Port = port,
            Uuid = uuid,
            Network = network,
            Flow = NullIfEmpty(query.GetValueOrDefault("flow"))
        };

        if (security is "tls" or "xtls" or "reality")
        {
            node.Tls = true;
            var rawSni = NonEmptyOr(query.GetValueOrDefault("sni"), NonEmptyOr(query.GetValueOrDefault("peer"), host));
            node.Servername = NullIfEmpty(StripIpv6Brackets(rawSni.Trim()));
            var alpn = SplitCsv(query.GetValueOrDefault("alpn"));
            if (alpn.Count > 0) node.Alpn = alpn;
            node.ClientFingerprint = NullIfEmpty(query.GetValueOrDefault("fp"));
            if (IsTruthy(query.GetValueOrDefault("allowInsecure")) || IsTruthy(query.GetValueOrDefault("insecure")))
                node.SkipCertVerify = true;
            if (security == "reality")
            {
                node.Reality = new RealityOptions
                {
                    PublicKey = query.GetValueOrDefault("pbk") ?? "",
                    ShortId = query.GetValueOrDefault("sid") ?? ""
                };
            }
        }

        ApplyTransport(node, network, host, path, query.GetValueOrDefault("serviceName"));
        return node;
    }

    private static ProxyNode? ParseTrojan(string link)
    {
        if (!TryParseStandardUri(link, out var uri, out var query, out var fragment)) return null;
        var server = StripIpv6Brackets(uri.Host.Trim());
        var port = uri.Port;
        var name = NonEmptyOr(fragment, $"{server}:{port}");
        var password = SafeUnescape(uri.UserInfo);
        var network = NonEmptyOr(query.GetValueOrDefault("type"), "tcp");
        var host = query.GetValueOrDefault("host") ?? "";
        var path = query.GetValueOrDefault("path") ?? "";
        var explicitSni = NonEmptyOr(query.GetValueOrDefault("sni"), query.GetValueOrDefault("peer") ?? "");
        string? resolvedSni = !string.IsNullOrWhiteSpace(explicitSni)
            ? StripIpv6Brackets(explicitSni.Trim())
            : (System.Net.IPAddress.TryParse(server, out _) ? null : server);

        var node = new ProxyNode
        {
            Type = "trojan",
            Name = name,
            Server = server,
            Port = port,
            Password = password,
            Tls = true,
            Servername = resolvedSni,
            Network = network,
            ClientFingerprint = NullIfEmpty(query.GetValueOrDefault("fp"))
        };

        var alpn = SplitCsv(query.GetValueOrDefault("alpn"));
        if (alpn.Count > 0) node.Alpn = alpn;
        if (IsTruthy(query.GetValueOrDefault("allowInsecure")) || IsTruthy(query.GetValueOrDefault("insecure")))
            node.SkipCertVerify = true;

        ApplyTransport(node, network, host, path, query.GetValueOrDefault("serviceName"));
        return node;
    }

    private static ProxyNode? ParseShadowsocks(string restInput)
    {
        var rest = restInput;
        var name = "";
        var hashIdx = rest.IndexOf('#');
        if (hashIdx >= 0)
        {
            name = SafeUnescape(rest[(hashIdx + 1)..]);
            rest = rest[..hashIdx];
        }

        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var qIdx = rest.IndexOf('?');
        if (qIdx >= 0)
        {
            query = ParseQueryString(rest.AsSpan(qIdx + 1));
            rest = rest[..qIdx];
        }

        string cipher, password, server;
        int port;

        var atIdx = rest.LastIndexOf('@');
        if (atIdx > 0)
        {
            var userPart = rest[..atIdx];
            var hostPart = rest[(atIdx + 1)..].TrimEnd('/');
            var plain = SafeUnescape(userPart);
            var cred = plain.Contains(':') ? plain : Base64DecodeUtf8(plain);
            var colon = cred.IndexOf(':');
            if (colon <= 0) return null;
            cipher = cred[..colon];
            password = cred[(colon + 1)..];
            if (!TrySplitHostPort(hostPart, out server, out port)) return null;
        }
        else
        {
            var decoded = Base64DecodeUtf8(rest.TrimEnd('/'));
            var decAt = decoded.LastIndexOf('@');
            if (decAt <= 0) return null;
            var cred = decoded[..decAt];
            var colon = cred.IndexOf(':');
            if (colon <= 0) return null;
            cipher = cred[..colon];
            password = cred[(colon + 1)..];
            if (!TrySplitHostPort(decoded[(decAt + 1)..], out server, out port)) return null;
        }

        var node = new ProxyNode
        {
            Type = "ss",
            Name = NonEmptyOr(name, $"{server}:{port}"),
            Server = server,
            Port = port,
            Cipher = cipher,
            Password = password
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
                    if (eq > 0)
                        rawOpts[parts[i][..eq]] = parts[i][(eq + 1)..];
                    else
                        rawOpts[parts[i]] = "true";
                }

                if (pluginName.Equals("obfs", StringComparison.OrdinalIgnoreCase) ||
                    pluginName.Equals("simple-obfs", StringComparison.OrdinalIgnoreCase) ||
                    pluginName.Equals("obfs-local", StringComparison.OrdinalIgnoreCase))
                {
                    node.Plugin = "obfs";
                    var normOpts = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    var mode = NonEmptyOr(rawOpts.GetValueOrDefault("obfs"), rawOpts.GetValueOrDefault("mode") ?? "");
                    var obfsHost = NonEmptyOr(rawOpts.GetValueOrDefault("obfs-host"), rawOpts.GetValueOrDefault("host") ?? "");
                    if (!string.IsNullOrEmpty(mode))
                        normOpts["mode"] = JsonSerializer.SerializeToElement(mode, Serialization.DartJsonContext.Compact.String);
                    if (!string.IsNullOrEmpty(obfsHost))
                        normOpts["host"] = JsonSerializer.SerializeToElement(obfsHost, Serialization.DartJsonContext.Compact.String);
                    node.PluginOpts = normOpts;
                }
                else
                {
                    node.Plugin = pluginName;
                    var opts = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    foreach (var kv in rawOpts)
                        opts[kv.Key] = JsonSerializer.SerializeToElement(kv.Value, Serialization.DartJsonContext.Compact.String);
                    node.PluginOpts = opts;
                }
            }
        }

        return node;
    }

    private static ProxyNode? ParseHysteria2(string link)
    {
        if (!TryParseStandardUri(link, out var uri, out var query, out var fragment)) return null;
        var server = uri.Host;
        var port = uri.Port;
        var password = NonEmptyOr(SafeUnescape(uri.UserInfo), query.GetValueOrDefault("password") ?? "");
        var node = new ProxyNode
        {
            Type = "hysteria2",
            Name = NonEmptyOr(fragment, $"{server}:{port}"),
            Server = server,
            Port = port,
            Password = password,
            Obfs = NullIfEmpty(query.GetValueOrDefault("obfs")),
            ObfsPassword = NullIfEmpty(query.GetValueOrDefault("obfs-password")),
            Servername = NullIfEmpty(StripIpv6Brackets((query.GetValueOrDefault("sni") ?? "").Trim()))
        };
        if (IsTruthy(query.GetValueOrDefault("insecure")) || IsTruthy(query.GetValueOrDefault("allowInsecure")))
            node.SkipCertVerify = true;
        var alpn = SplitCsv(query.GetValueOrDefault("alpn"));
        if (alpn.Count > 0) node.Alpn = alpn;
        return node;
    }

    private static ProxyNode? ParseTuic(string link)
    {
        if (!TryParseStandardUri(link, out var uri, out var query, out var fragment)) return null;
        var server = StripIpv6Brackets(uri.Host.Trim());
        var port = uri.Port;
        var userInfo = uri.UserInfo;
        var colon = userInfo.IndexOf(':');
        var uuid = colon >= 0 ? SafeUnescape(userInfo[..colon]) : SafeUnescape(userInfo);
        var password = colon >= 0 ? SafeUnescape(userInfo[(colon + 1)..]) : "";

        var node = new ProxyNode
        {
            Type = "tuic",
            Name = NonEmptyOr(fragment, $"{server}:{port}"),
            Server = server,
            Port = port,
            Uuid = uuid,
            Password = password,
            CongestionControl = NonEmptyOr(query.GetValueOrDefault("congestion_control"), "bbr"),
            UdpRelayMode = NonEmptyOr(query.GetValueOrDefault("udp_relay_mode"), "native"),
            Servername = NullIfEmpty(StripIpv6Brackets((query.GetValueOrDefault("sni") ?? "").Trim()))
        };
        if (IsTruthy(query.GetValueOrDefault("allow_insecure")) || IsTruthy(query.GetValueOrDefault("insecure")))
            node.SkipCertVerify = true;
        var alpn = SplitCsv(query.GetValueOrDefault("alpn"));
        if (alpn.Count > 0) node.Alpn = alpn;
        return node;
    }

    private static ProxyNode? ParseAnyTls(string link)
    {
        if (!TryParseStandardUri(link, out var uri, out var query, out var fragment)) return null;
        var server = StripIpv6Brackets(uri.Host.Trim());
        var port = uri.Port;
        var password = NonEmptyOr(SafeUnescape(uri.UserInfo), query.GetValueOrDefault("password") ?? "");

        var node = new ProxyNode
        {
            Type = "anytls",
            Name = NonEmptyOr(fragment, $"{server}:{port}"),
            Server = server,
            Port = port,
            Password = password,
            Servername = NullIfEmpty(StripIpv6Brackets(NonEmptyOr(query.GetValueOrDefault("sni"), query.GetValueOrDefault("peer") ?? "").Trim())),
            ClientFingerprint = NullIfEmpty(query.GetValueOrDefault("fp"))
        };
        if (IsTruthy(query.GetValueOrDefault("insecure")) || IsTruthy(query.GetValueOrDefault("allowInsecure")))
            node.SkipCertVerify = true;
        var alpn = SplitCsv(query.GetValueOrDefault("alpn"));
        if (alpn.Count > 0) node.Alpn = alpn;
        return node;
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
                node.H2Opts = new H2Options
                {
                    Path = string.IsNullOrEmpty(path) ? "/" : path,
                    Host = string.IsNullOrEmpty(host) ? null : [host]
                };
                break;
            case "grpc":
                node.GrpcOpts = new GrpcOptions
                {
                    ServiceName = NonEmptyOr(serviceName, path)
                };
                break;
        }
    }

    private static bool TryParseStandardUri(
        string link,
        out Uri uri,
        out Dictionary<string, string> query,
        out string fragment)
    {
        uri = null!;
        query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        fragment = "";

        var hashIdx = link.IndexOf('#');
        var withoutHash = hashIdx >= 0 ? link[..hashIdx] : link;
        if (hashIdx >= 0)
            fragment = SafeUnescape(link[(hashIdx + 1)..]);

        if (!Uri.TryCreate(withoutHash, UriKind.Absolute, out var parsed) || parsed.Port <= 0)
            return false;

        uri = parsed;
        if (!string.IsNullOrEmpty(parsed.Query))
            query = ParseQueryString(parsed.Query.AsSpan().TrimStart('?'));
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
            if (eq >= 0)
                map[SafeUnescape(part[..eq].ToString())] = SafeUnescape(part[(eq + 1)..].ToString());
            else
                map[SafeUnescape(part.ToString())] = "";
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
        {
            var item = span[range].Trim();
            if (!item.IsEmpty)
                list.Add(item.ToString());
        }
        return list;
    }

    private static string GetJsonStr(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return "";
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString() ?? "",
            JsonValueKind.Number => el.GetRawText(),
            _ => ""
        };
    }

    private static int GetJsonInt(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n)) return n;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return 0;
    }

    private static bool IsTruthy(string? s) =>
        string.Equals(s, "1", StringComparison.Ordinal) ||
        string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);

    private static string NonEmptyOr(string? a, string fallback) =>
        !string.IsNullOrWhiteSpace(a) ? a : fallback;

    private static string? NullIfEmpty(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null : s;
}
