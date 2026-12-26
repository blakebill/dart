using System.Buffers;
using System.Collections.Frozen;
using Dart.Core.Models;
using AC = Dart.Core.Models.AppConstants;
using JK = System.Text.Json.JsonValueKind;
using SC = System.StringComparer;

namespace Dart.Core.Parsers;

/// <summary>
/// Shared protocol compatibility rules, node/dialer normalizers, and Clash rule token helpers
/// placed in the Parsers layer so Parsers never depend upward on Converter.
/// </summary>
public static class ProxyProtocolCatalog {
    private const StringComparison Ord = StringComparison.Ordinal, Ci = StringComparison.OrdinalIgnoreCase;
    private static readonly SC OrdCmp = SC.Ordinal, CiCmp = SC.OrdinalIgnoreCase;
    private static bool Eq(string? a, string? b) => string.Equals(a, b, Ord);
    private static bool EqI(string? a, string? b) => string.Equals(a, b, Ci);
    private static FrozenSet<string> WordSet(string s, bool ci = true) => s.Split(' ').ToFrozenSet(ci ? CiCmp : OrdCmp);

    internal static readonly FrozenSet<string> SupportedProxyTypes =
        WordSet("direct reject reject-drop socks5 http ss trojan vless vmess anytls hysteria2 tuic halo", false);
    private static readonly FrozenSet<string> SupportedHaloNetworks = WordSet("auto quic h3 h2 tcp");
    private static readonly FrozenSet<string> SupportedHaloFlows = WordSet("auto halo-splice splice halo-cdn cdn");
    internal static readonly FrozenSet<string> SupportedHaloUdpRelayModes = WordSet("auto quic native stream h2 tcp");
    private static readonly FrozenSet<string> SupportedSsCiphers = WordSet(
        "aes-128-gcm aes-256-gcm chacha20-ietf-poly1305 chacha20-poly1305 " +
        "2022-blake3-aes-128-gcm 2022-blake3-aes-256-gcm 2022-blake3-chacha20-poly1305");
    internal static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> KnownRuleTypeLookup = WordSet(
        "DOMAIN-SUFFIX DOMAIN DOMAIN-KEYWORD DOMAIN-WILDCARD DOMAIN-REGEX IP-CIDR IP-CIDR6 IP-ASN SRC-IP-ASN " +
        "GEOIP GEOSITE PROCESS-NAME PROCESS-PATH RULE-SET MATCH FINAL AND OR NOT DST-PORT SRC-IP-CIDR SRC-PORT NETWORK")
        .GetAlternateLookup<ReadOnlySpan<char>>();
    internal static readonly FrozenSet<string> ReservedNodeNamesIgnoreCase = AppConstants.ReservedNodeNames.ToFrozenSet(CiCmp);
    private static readonly SearchValues<char> HexChars = SearchValues.Create("0123456789abcdefABCDEF");

    public static string? ExtractDialerProxy(ProxyNode n) {
        var raw = ExtractNodeStr(n, "dialer-proxy", null) ?? ExtractNodeStr(n, "detour", n.DialerProxy);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Replace('\r', ' ').Replace('\n', ' ').Replace(',', ' ').Trim();
        return clean.Length == 0 || EqI(clean, "direct") ? null : clean;
    }

    public static bool HasDialerProxy(ProxyNode n) => ExtractDialerProxy(n) != null;

    public static string NormalizeDialerTargetToken(string dialer) {
        var t = dialer.Trim();
        return EqI(t, AC.AutoGroup) ? AC.AutoGroup : EqI(t, AC.SmartGroup) ? AC.SmartGroup
            : EqI(t, AC.FallbackGroup) ? AC.FallbackGroup : t;
    }

    public static string NormalizeProxyType(ProxyNode node) {
        var raw = ExtractNodeStr(node, "type", node.Type);
        if (string.IsNullOrEmpty(raw)) return "";
        return raw switch {
            "ss" or "trojan" or "vless" or "vmess" or "anytls" or "hysteria2" or "tuic" or "halo"
                or "http" or "socks5" or "direct" or "reject" or "reject-drop" => raw,
            "shadowsocks" => "ss",
            "hy2" => "hysteria2",
            "socks" => "socks5",
            "https" => "http",
            _ => raw.ToLowerInvariant() switch {
                "shadowsocks" => "ss",
                "hy2" => "hysteria2",
                "socks" => "socks5",
                "https" => "http",
                var t => t
            }
        };
    }

    public static string NormalizeHaloFlow(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch {
        "halo-splice" or "splice" => "halo-splice",
        "halo-cdn" or "cdn" => "halo-cdn",
        _ => "auto"
    };

    public static string NormalizeHaloNetwork(string? raw, string? flow = null) =>
        NormalizeHaloFlow(flow) == "halo-cdn" && (string.IsNullOrWhiteSpace(raw) || EqI(raw.Trim(), "auto")) ? "h2"
        : (raw ?? "").Trim().ToLowerInvariant() switch { "quic" or "h3" => "quic", "h2" => "h2", "tcp" => "tcp", _ => "auto" };

    public static string NormalizeHaloUdpRelayMode(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch {
        "quic" or "native" => "quic",
        "stream" or "h2" or "tcp" => "stream",
        _ => "auto"
    };

    public static string ExtractHaloUdpRelayMode(ProxyNode n) =>
        NormalizeHaloUdpRelayMode(ExtractNodeStr(n, "udp-relay-mode", n.UdpRelayMode));

    public static bool IsNodeSupported(ProxyNode node, out string? reason, bool supportsHalo = true) =>
        (reason = GetUnsupportedReason(node, supportsHalo)) == null;

    private static string? ValidateAllowedOption(string? value, FrozenSet<string> allowed, string prefix) =>
        !string.IsNullOrEmpty(value) && !allowed.Contains(value) ? $"{prefix}:{value.ToLowerInvariant()}" : null;

    private static string? GetUnsupportedReason(ProxyNode n, bool supportsHalo) {
        var t = NormalizeProxyType(n);
        if (!SupportedProxyTypes.Contains(t)) return t.Length == 0 ? "protocol:unknown" : $"protocol:{t}";
        if (t == "halo") {
            if (!supportsHalo) return "halo-core-unsupported";
            if (string.IsNullOrEmpty(n.ProviderName) && string.IsNullOrEmpty(ExtractNodeStr(n, "password", n.Password)))
                return "halo-password-missing";
            var hf = ExtractNodeStr(n, "flow", n.Flow);
            if (ValidateAllowedOption(hf, SupportedHaloFlows, "halo-flow") is { } flowErr) return flowErr;
            var hn = ExtractNodeStr(n, "network", n.Network);
            if (ValidateAllowedOption(hn, SupportedHaloNetworks, "halo-network") is { } netErr) return netErr;
            var isCdn = NormalizeHaloFlow(hf) == "halo-cdn";
            if (isCdn && !string.IsNullOrEmpty(hn) && !EqI(hn, "h2") && !EqI(hn, "auto")) return "halo-cdn-transport";
            var hu = ExtractNodeStr(n, "udp-relay-mode", n.UdpRelayMode);
            if (ValidateAllowedOption(hu, SupportedHaloUdpRelayModes, "halo-udp-relay-mode") is { } udpErr) return udpErr;
            if (isCdn && !string.IsNullOrEmpty(hu) && NormalizeHaloUdpRelayMode(hu) == "quic") return "halo-cdn-transport";
            var ho = ExtractNodeStr(n, "obfs", n.Obfs);
            if (!string.IsNullOrEmpty(ho) && (!EqI(ho, "salamander")
                || string.IsNullOrEmpty(ExtractNodeStr(n, "obfs-password", n.ObfsPassword))))
                return "halo-obfs-invalid";
        }
        if (t == "ss" && ValidateAllowedOption(ExtractNodeStr(n, "cipher", n.Cipher), SupportedSsCiphers, "ss-cipher") is { } cErr)
            return cErr;
        if (t == "vless") {
            var flow = ExtractNodeStr(n, "flow", n.Flow);
            var isVis = EqI(flow, "xtls-rprx-vision") || EqI(flow, "xtls-rprx-vision-udp443");
            if (!string.IsNullOrEmpty(flow) && !isVis) return $"vless-flow:{flow.ToLowerInvariant()}";
            var hasRel = TryReadReality(n, out var pk, out var sid, out var bad);
            if (isVis && ((ExtractNodeStr(n, "network", n.Network) is { } net && !EqI(net, "tcp"))
                || !(ExtractNodeBool(n, "tls", n.Tls) || hasRel)))
                return "vless-vision-transport";
            if (hasRel && (bad || !IsValidRealityPublicKey(pk) || !IsValidRealityShortId(sid))) return "vless-reality-invalid";
        }
        return ExtractDialerProxy(n) is { } dp && !string.IsNullOrWhiteSpace(n.Name) && Eq(dp, n.Name.Trim())
            ? "dialer-proxy-invalid" : null;
    }

    internal static bool TryReadReality(ProxyNode n, out string? pk, out string? sid, out bool bad) {
        (pk, sid, bad) = (n.Reality?.PublicKey?.Trim(), n.Reality?.ShortId?.Trim(), false);
        if (n.RawProxy?.TryGetValue("reality-opts", out var el) == true && el.ValueKind == JK.Object) {
            pk = sid = null;
            if (el.TryGetProperty("public-key", out var p) && p.ValueKind is not (JK.Null or JK.Undefined)) {
                if (p.ValueKind != JK.String) return bad = true;
                pk = p.GetString()?.Trim();
            }
            if (el.TryGetProperty("short-id", out var s) && s.ValueKind is not (JK.Null or JK.Undefined))
                if ((sid = s.ValueKind is JK.String or JK.Number ? ClashYamlParser.ScalarStr(s)?.Trim() : null) == null)
                    return bad = true;
        }
        return !string.IsNullOrWhiteSpace(pk) || !string.IsNullOrWhiteSpace(sid);
    }

    internal static bool IsValidRealityPublicKey(string? raw) {
        if (string.IsNullOrWhiteSpace(raw) || raw.AsSpan().Trim() is not { Length: >= 43 and <= 44 } t) return false;
        Span<char> norm = stackalloc char[44];
        Span<byte> dec = stackalloc byte[32];
        bool std = false, url = false;
        int len = 0;
        for (var i = 0; i < t.Length; i++) {
            var c = t[i];
            if (char.IsAsciiLetterOrDigit(c) || (c == '=' && i == 43)) norm[len++] = c;
            else if (c is '+' or '/') { std = true; norm[len++] = c; } else if (c is '-' or '_') { url = true; norm[len++] = c == '-' ? '+' : '/'; } else return false;
        }
        if (std && url) return false;
        if (len == 43) norm[len++] = '=';
        return len == 44 && norm[43] == '=' && Convert.TryFromBase64Chars(norm, dec, out var w) && w == 32;
    }

    internal static bool IsValidRealityShortId(string? raw) =>
        string.IsNullOrEmpty(raw) || (raw.Length <= 16 && !raw.AsSpan().ContainsAnyExcept(HexChars));

    internal static bool ExtractNodeBool(ProxyNode n, string k, bool? fb) => n.RawProxy?.TryGetValue(k, out var el) == true
        ? el.ValueKind switch {
            JK.True => true,
            JK.False => false,
            JK.String when bool.TryParse(el.GetString(), out var b) => b,
            _ => fb == true
        } : fb == true;

    internal static string? ExtractNodeStr(ProxyNode n, string k, string? fb) =>
        n.RawProxy?.TryGetValue(k, out var el) == true && el.ValueKind == JK.String && el.GetString()?.Trim() is { Length: > 0 } s
            ? s : string.IsNullOrWhiteSpace(fb) ? null : fb.Trim();

    public static string? NormalizePacketEncodingValue(string? raw) => (raw ?? "").Trim() switch {
        "" => null,
        var pe when EqI(pe, "xudp") || EqI(pe, "packetaddr") => "xudp",
        var pe when EqI(pe, "none") => "none",
        _ => null
    };

    internal static string AllocateUniqueNodeName(string baseName, HashSet<string> used, Dictionary<string, int> nextSuffix) {
        var name = baseName;
        if (!ReservedNodeNamesIgnoreCase.Contains(name) && !used.Contains(name)) {
            nextSuffix[baseName] = 2;
        } else {
            var sfx = nextSuffix.GetValueOrDefault(baseName, 2);
            while (ReservedNodeNamesIgnoreCase.Contains(name = $"{baseName} {sfx}") || used.Contains(name)) sfx++;
            nextSuffix[baseName] = sfx + 1;
        }
        used.Add(name);
        return name;
    }

    public static bool TrySplitClashRule(string raw, out string type, out string payload, out string target, out string[] extras) {
        if (!string.IsNullOrWhiteSpace(raw)) return TrySplitClashRule(raw.AsSpan(), out type, out payload, out target, out extras);
        (type, payload, target, extras) = ("", "", "", []);
        return false;
    }

    internal static bool TrySplitClashRule(
        ReadOnlySpan<char> raw, out string type, out string payload, out string target, out string[] extras) {
        (type, payload, target, extras) = ("", "", "", []);
        var text = raw.Trim();
        var fc = text.IndexOf(',');
        if (fc <= 0 || text[..fc].Trim() is not { IsEmpty: false } typeSpan) return false;
        type = NormalizeKnownRuleType(typeSpan);
        var rest = text[(fc + 1)..].Trim();
        if (type is "MATCH" or "FINAL") return TrySplitTargetAndExtras(rest, out target, out extras);
        if (type is "AND" or "OR" or "NOT") {
            if (FindMatchingParen(rest, 0) is not (> 0 and var close)) return false;
            var tail = rest[(close + 1)..].TrimStart();
            if (tail.IsEmpty || tail[0] != ',' || !TrySplitTargetAndExtras(tail[1..], out target, out extras)) return false;
            payload = rest[..(close + 1)].Trim().ToString();
            return true;
        }
        if (type.EndsWith("-REGEX", Ord)) {
            var w = rest;
            List<string>? trailing = null;
            while (w.LastIndexOf(',') is > 0 and var lc) {
                var tok = w[(lc + 1)..].Trim();
                if (tok.Equals("no-resolve", Ci) || tok.Equals("src", Ci) || tok.Equals("pre-matching", Ci)) {
                    (trailing ??= new(2)).Add(tok.ToString());
                    w = w[..lc].TrimEnd();
                    continue;
                }
                var rp = w[..lc].Trim();
                if (tok.IsEmpty || rp.IsEmpty) return false;
                (payload, target) = (rp.ToString(), tok.ToString());
                if (trailing != null) {
                    trailing.Reverse();
                    extras = [.. trailing];
                }
                return true;
            }
            return false;
        }
        var sc = rest.IndexOf(',');
        if (sc <= 0 || rest[..sc].Trim() is not { IsEmpty: false } ps
            || !TrySplitTargetAndExtras(rest[(sc + 1)..], out target, out extras))
            return false;
        payload = ps.ToString();
        return true;
    }

    internal static int FindMatchingParen(ReadOnlySpan<char> s, int openIdx) {
        if (openIdx >= s.Length || s[openIdx] != '(') return -1;
        for (int d = 0, i = openIdx; i < s.Length; i++)
            if (s[i] == '(') d++;
            else if (s[i] == ')' && --d == 0) return i;
        return -1;
    }

    internal static bool TrySplitTargetAndExtras(ReadOnlySpan<char> span, out string target, out string[] extras) {
        var c = span.IndexOf(',');
        var ts = (c >= 0 ? span[..c] : span).Trim();
        if (ts.IsEmpty) { (target, extras) = ("", []); return false; }
        (target, extras) = (ts.ToString(), c >= 0 ? ParseExtraTokens(span[(c + 1)..]) : []);
        return true;
    }

    internal static string NormalizeKnownRuleType(ReadOnlySpan<char> s) => NormalizeKnownRuleType(s, out _);

    internal static string NormalizeKnownRuleType(ReadOnlySpan<char> s, out bool exact) {
        exact = true;
        switch (s.Length) {
            case 13 when s.SequenceEqual("DOMAIN-SUFFIX"): return "DOMAIN-SUFFIX";
            case 7 when s.SequenceEqual("IP-CIDR"): return "IP-CIDR";
            case 6 when s.SequenceEqual("DOMAIN"): return "DOMAIN";
            case 14 when s.SequenceEqual("DOMAIN-KEYWORD"): return "DOMAIN-KEYWORD";
            case 8 when s.SequenceEqual("IP-CIDR6"): return "IP-CIDR6";
            case 7 when s.SequenceEqual("GEOSITE"): return "GEOSITE";
            case 5 when s.SequenceEqual("GEOIP"): return "GEOIP";
            case 5 when s.SequenceEqual("MATCH"): return "MATCH";
            default:
                exact = false;
                return KnownRuleTypeLookup.TryGetValue(s, out var c) ? c : s.ToString().ToUpperInvariant();
        }
    }

    internal static string FormatClashRule(string type, ReadOnlySpan<char> payload, string target, IReadOnlyList<string>? ex = null) =>
        ex is { Count: > 0 } ? $"{type},{payload},{target},{string.Join(',', ex)}" : $"{type},{payload},{target}";

    internal static string[] ParseExtraTokens(ReadOnlySpan<char> tail) {
        var t = tail.Trim();
        if (t.IsEmpty) return [];
        if (t.IndexOf(',') < 0) return [t.ToString()];
        List<string>? list = null;
        foreach (var r in t.Split(',')) if (t[r].Trim() is { IsEmpty: false } tok) (list ??= new(2)).Add(tok.ToString());
        return list == null ? [] : [.. list];
    }
}
