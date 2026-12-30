using System.Buffers;
using System.Buffers.Text;
using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using Dart.Core.Parsers;
using static Dart.Core.Parsers.ProxyProtocolCatalog;
using AC = Dart.Core.Models.AppConstants;
using JK = System.Text.Json.JsonValueKind;
using SC = System.StringComparer;

namespace Dart.Core.Converter;

public sealed class CoreConfigBuildOptions {
    public AppSettings Settings { get; init; } = new();
    public string? Selected { get; init; }
    public string ClashApiSecret { get; init; } = "";
    public bool KernelSmart { get; init; }
    public bool KernelSmartMode { get; init; }
    public bool SupportsTunStrictRoute { get; init; } = true;
    public bool SupportsTunAutoDetectInterface { get; init; } = true;
    public bool SupportsProxyIpVersion { get; init; } = true;
    public bool HasGeoData { get; init; } = true;
    public bool SupportsHalo { get; init; } = true;
    public IReadOnlyList<string> ExtraRules { get; init; } = [];
    public string? TunInet4Cidr { get; init; }
    public string? FakeIpRange { get; init; }
    public ProfileMergeOverlay? ProfileMergeOverlay { get; init; }
}

public sealed class BuiltCoreConfig {
    public string Yaml { get; init; } = "";
    public int GeneratedNodes { get; init; }
    public int DroppedNodes { get; init; }
    public int IncompatibleNodes { get; init; }
    public int GeneratedRules { get; init; }
    public IReadOnlyList<string> IncompatibleReasons { get; init; } = [];
    public NodeDropDiagnostics? DropDiagnostics { get; init; }
    public IReadOnlyList<string> Rules { get; init; } = [];
    public IReadOnlyList<PolicyGroup> ExpandedGroups { get; init; } = [];
    public IReadOnlyDictionary<string, string> EffectiveOverrides { get; init; } = new Dictionary<string, string>(SC.Ordinal);
    public bool LocalNodeTakeover { get; init; }

    public NodeDropDiagnostics ToDropDiagnostics(string source = "activation") {
        if (DropDiagnostics is { HasDrops: true } existing) return existing.Clone(source);
        var diag = new NodeDropDiagnostics { Source = source };
        if (DroppedNodes <= 0 && IncompatibleNodes <= 0) return diag;
        var total = Math.Max(DroppedNodes, IncompatibleNodes);
        if (IncompatibleReasons.Count > 0) {
            foreach (var r in IncompatibleReasons)
                diag.ReasonCounts[r] = diag.ReasonCounts.GetValueOrDefault(r) + 1;
        } else {
            diag.ReasonCounts["unemittable-node"] = total;
        }
        diag.SetSkippedCountForSummary(total);
        return diag;
    }

    public ProfileActivationResult ToActivationResult(string profileId) => new() {
        ProfileId = profileId,
        GeneratedNodes = GeneratedNodes,
        DroppedNodes = DroppedNodes,
        IncompatibleNodes = IncompatibleNodes,
        IncompatibleReasons = IncompatibleReasons,
        DropDiagnostics = DroppedNodes > 0 || IncompatibleNodes > 0 ? ToDropDiagnostics("activation") : null
    };
}

public static partial class CoreConfigBuilder {
    private const StringComparison Ord = StringComparison.Ordinal, Ci = StringComparison.OrdinalIgnoreCase;
    private const StringSplitOptions TrimSplit = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
    private static readonly SC OrdCmp = SC.Ordinal, CiCmp = SC.OrdinalIgnoreCase;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly TimeSpan RxTimeout = TimeSpan.FromMilliseconds(100);
    private static bool Eq(string? a, string? b) => string.Equals(a, b, Ord);
    private static bool EqI(string? a, string? b) => string.Equals(a, b, Ci);
    private static string Or(string? v, string fb) => string.IsNullOrEmpty(v) ? fb : v;
    private static FrozenSet<string> WordSet(string s, bool ci = true) => s.Split(' ').ToFrozenSet(ci ? CiCmp : OrdCmp);

    internal static readonly FrozenSet<string> SupportedProxyTypes = ProxyProtocolCatalog.SupportedProxyTypes;
    internal static readonly FrozenSet<string> SupportedHaloUdpRelayModes = ProxyProtocolCatalog.SupportedHaloUdpRelayModes;
    private static readonly FrozenSet<string> WellKnownDomesticDnsHosts = WordSet(
        "223.5.5.5 223.6.6.6 119.29.29.29 119.28.28.28 114.114.114.114 114.114.115.115 180.76.76.76 1.2.4.8 " +
        "2400:3200::1 2400:3200:baba::1 2402:4e00:: dns.alidns.com doh.pub sm2.doh.pub dot.pub");
    private static readonly FrozenSet<string> WellKnownForeignPublicDnsHosts = WordSet(
        "1.1.1.1 1.0.0.1 8.8.8.8 8.8.4.4 9.9.9.9 149.112.112.112 208.67.222.222 208.67.220.220 " +
        "2606:4700:4700::1111 2606:4700:4700::1001 2001:4860:4860::8888 2001:4860:4860::8844 " +
        "cloudflare-dns.com one.one.one.one dns.google dns.quad9.net doh.opendns.com");
    internal static readonly FrozenSet<string> ReservedNodeNamesIgnoreCase = ProxyProtocolCatalog.ReservedNodeNamesIgnoreCase;
    private static readonly FrozenSet<string> YamlScalars = WordSet("true false null ~ yes no y n on off .inf +.inf -.inf .nan");
    private static readonly string[] BaseFakeIpFilters = (
        "*.lan *.local localhost localhost.* time.*.com ntp.*.com +.msftconnecttest.com +.msftncsi.com " +
        "+.stun.*.* +.stun.*.*.* +.stun.*.*.*.* +.market.xiaomi.com").Split(' ');
    private static readonly SearchValues<char> CtrlChars = SearchValues.Create(
        [.. Enumerable.Range(0, 32).Select(static i => (char)i), '\x7f', '\u0085', '\u2028', '\u2029']);
    private static readonly SearchValues<char> QuoteStarts = SearchValues.Create("*&![]{}%@`|>'\"?,-+.<=");
    private static readonly SearchValues<char> RuleStarts = SearchValues.Create("'\"&*!|>%@`[]{},?-:#<=");
    private static readonly SearchValues<char> ColonOrHash = SearchValues.Create(":#");
    private static readonly SearchValues<char> PlainRuleBodyChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-,/+()=~^$");

    private const string StaticCoreDefaultsYaml =
        "tcp-concurrent: true\nunified-delay: true\nkeep-alive-idle: 15\nkeep-alive-interval: 15\n" +
        "geodata-mode: true\ngeodata-loader: memconservative\ngeo-auto-update: false\n";
    private const string StaticProfileYaml = "profile:\n  store-selected: false\n  store-fake-ip: true\n";
    private const string StaticSnifferHeadYaml =
        "sniffer:\n  enable: true\n  force-dns-mapping: true\n  parse-pure-ip: true\n  override-destination: true\n" +
        "  sniff:\n    HTTP:\n      ports:\n        - 80\n        - '8080-8880'\n      override-destination: true\n" +
        "    TLS:\n      ports:\n        - 443\n        - 8443\n    QUIC:\n      ports:\n        - 443\n        - 8443\n" +
        "  skip-domain:\n    - Mijia Cloud\n    - '+.push.apple.com'\n";
    private const string StaticSnifferYaml = StaticSnifferHeadYaml +
        "  skip-dst-address:\n    - '127.0.0.0/8'\n    - '10.0.0.0/8'\n    - '172.16.0.0/12'\n    - '192.168.0.0/16'\n" +
        "    - '169.254.0.0/16'\n    - '100.64.0.0/10'\n    - '224.0.0.0/4'\n    - 'fc00::/7'\n    - 'fe80::/10'\n    - 'ff00::/8'\n" +
        "    - '::1/128'\n";
    private const string StaticProfileAndSnifferYaml = StaticProfileYaml + StaticSnifferYaml;
    private static readonly string[] LoopbackSkipCidrs = ["127.0.0.0/8", "169.254.0.0/16", "fe80::/10", "::1/128"];
    private static readonly string[] FullSkipCidrs = [
        "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16",
        "100.64.0.0/10", "224.0.0.0/4", "fc00::/7", "fe80::/10", "ff00::/8", "::1/128"
    ];

    // --- Fluent PooledBufferWriter<char> YAML Writer ---
    private readonly ref struct YamlWriter(PooledBufferWriter<char> buf, int indent = 0) {
        public YamlWriter Indented(int d = 2) => new(buf, indent + d);
        public void Raw(ReadOnlySpan<char> t) { t.CopyTo(buf.GetSpan(t.Length)); buf.Advance(t.Length); }
        private void Ch(char c) { buf.GetSpan(1)[0] = c; buf.Advance(1); }
        private void Pad(int x = 0) {
            var n = indent + x;
            if (n <= 0) return;
            buf.GetSpan(n)[..n].Fill(' '); buf.Advance(n);
        }
        private void Key(string k, string tail = ":\n", bool inline = false) {
            if (!inline) Pad();
            WriteScalar(k); Raw(tail);
        }
        public YamlWriter Sub(string k) { Key(k); return Indented(); }
        public YamlWriter SeqObj(string k, string v) {
            Pad(); Raw("- ");
            Prop(k, v, true); return Indented();
        }
        public void Prop(string k, string v, bool inline = false) {
            Key(k, ": ", inline);
            WriteScalar(v); Ch('\n');
        }
        public void PropQuoted(string k, string v) {
            Key(k, ": ");
            WriteDoubleQuoted(v); Ch('\n');
        }
        public void Prop(string k, int v) {
            Key(k, ": ");
            var d = buf.GetSpan(13);
            v.TryFormat(d, out var n, default, Inv);
            d[n] = '\n'; buf.Advance(n + 1);
        }
        public void Prop(string k, bool v) { Key(k, ": "); Raw(v ? "true\n" : "false\n"); }
        public void Opt(string k, string? v) { if (!string.IsNullOrEmpty(v)) Prop(k, v); }
        public void OptQuoted(string k, string? v) { if (!string.IsNullOrEmpty(v)) PropQuoted(k, v); }
        public void Opt(string k, int? v) { if (v.HasValue) Prop(k, v.Value); }
        public void Opt(string k, bool? v) { if (v.HasValue) Prop(k, v.Value); }
        public void Opts(params ReadOnlySpan<(string K, string? V)> ps) { foreach (var (k, v) in ps) Opt(k, v); }
        public void Seq(string k, IEnumerable<string> items) {
            var any = false;
            foreach (var x in items) {
                if (!any) { Key(k); any = true; }
                Pad(2); Raw("- ");
                WriteScalar(x); Ch('\n');
            }
            if (!any) Key(k, ": []\n");
        }
        public void SeqMap(string k, PolicyTable t) {
            if (t.Entries.Count == 0) return;
            var sub = Sub(k);
            foreach (var (ek, _, v) in t.Entries) sub.Seq(ek, v);
        }
        public void WriteRulesBatch(List<string> rules) {
            Raw("rules:\n");
            var span = CollectionsMarshal.AsSpan(rules);
            int est = 0, pos = 0;
            foreach (var r in span) est += r.Length + 5;
            var dst = buf.GetSpan(est);
            foreach (var r in span) {
                var s = r.AsSpan();
                if (s.Length > 0 && char.IsAsciiLetterUpper(s[0]) && s.IndexOfAnyExcept(PlainRuleBodyChars) < 0) {
                    int need = s.Length + 5;
                    if (pos + need > dst.Length) {
                        buf.Advance(pos); pos = 0;
                        dst = buf.GetSpan(Math.Max(need, 65536));
                    }
                    (dst[pos], dst[pos + 1], dst[pos + 2], dst[pos + 3]) = (' ', ' ', '-', ' ');
                    s.CopyTo(dst[(pos + 4)..]);
                    dst[pos + need - 1] = '\n'; pos += need;
                } else {
                    if (pos > 0) { buf.Advance(pos); pos = 0; }
                    Raw("  - "); WriteScalar(r, true);
                    Ch('\n'); dst = buf.GetSpan(65536);
                }
            }
            if (pos > 0) buf.Advance(pos);
        }
        public void WriteScalar(string v, bool isRule = false) {
            var s = v.AsSpan();
            if (s.IsEmpty) { Raw("''"); return; }
            if (NeedsDoubleQuote(s)) { WriteDoubleQuoted(s); return; }
            var q = char.IsWhiteSpace(s[0]) || char.IsWhiteSpace(s[^1]) || (isRule
                ? s[^1] == ':' || RuleStarts.Contains(s[0]) || s.Contains(": ", Ord) || s.Contains(" #", Ord)
                : YamlScalars.Contains(v) || char.IsDigit(s[0]) || QuoteStarts.Contains(s[0]) || s.ContainsAny(ColonOrHash));
            if (!q) { Raw(s); return; }
            Ch('\'');
            if (s.IndexOf('\'') < 0) Raw(s);
            else foreach (var c in s) { if (c == '\'') Raw("''"); else Ch(c); }
            Ch('\'');
        }
        private void WriteDoubleQuoted(ReadOnlySpan<char> s) {
            Ch('"');
            for (var i = 0; i < s.Length; i++) {
                var c = s[i];
                var esc = c switch {
                    '\\' => "\\\\",
                    '"' => "\\\"",
                    '\r' => "\\r",
                    '\n' => "\\n",
                    '\t' => "\\t",
                    '\0' => "\\0",
                    '\x7f' => "\\x7f",
                    '\u0085' => "\\u0085",
                    '\u2028' => "\\u2028",
                    '\u2029' => "\\u2029",
                    _ => null
                };
                if (esc != null) Raw(esc);
                else if (c < 0x20) Raw(string.Create(Inv, $"\\x{(int)c:x2}"));
                else if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { Ch(c); Ch(s[++i]); } else if (char.IsSurrogate(c)) Raw(string.Create(Inv, $"\\u{(int)c:x4}"));
                else Ch(c);
            }
            Ch('"');
        }
        public void JsonProp(string k, JsonElement el, bool inline = false) { Key(k, ":", inline); JsonVal(el); }
        public void JsonDict(IReadOnlyDictionary<string, JsonElement> d) {
            if (!HasAnyUpperKey(d)) {
                foreach (var (k, v) in d) if (v.ValueKind is not (JK.Null or JK.Undefined)) JsonProp(k, v);
                return;
            }
            JsonProps(DedupeJsonProps(d), false);
        }
        private void JsonVal(JsonElement el, bool item = false) {
            if (item) Pad();
            var pfx = item ? "-" : "";
            switch (el.ValueKind) {
                case JK.String:
                    Raw(pfx); Ch(' ');
                    WriteScalar(el.GetString() ?? ""); Ch('\n');
                    break;
                case JK.Number:
                    Raw(pfx); Ch(' ');
                    Raw(el.GetRawText()); Ch('\n');
                    break;
                case JK.Array when el.GetArrayLength() > 0:
                    Raw(pfx); Ch('\n');
                    foreach (var x in el.EnumerateArray()) Indented().JsonVal(x, true);
                    break;
                case JK.Object when DedupeJsonProps(el) is { Count: > 0 } p:
                    Raw(item ? "- " : "\n"); Indented().JsonProps(p, item);
                    break;
                default:
                    Raw(pfx);
                    Raw(el.ValueKind switch {
                        JK.Array => " []\n",
                        JK.Object => " {}\n",
                        JK.True => " true\n",
                        JK.False => " false\n",
                        _ => " null\n"
                    });
                    break;
            }
        }
        private void JsonProps(List<(string Key, JsonElement Val)> props, bool firstInline) {
            for (var n = 0; n < props.Count; n++) JsonProp(props[n].Key, props[n].Val, firstInline && n == 0);
        }
    }

    private static bool NeedsDoubleQuote(ReadOnlySpan<char> s) {
        if (s.ContainsAny(CtrlChars)) return true;
        if (!s.ContainsAnyInRange('\uD800', '\uDFFF')) return false;
        for (var i = 0; i < s.Length; i++)
            if (char.IsHighSurrogate(s[i])) { if (++i >= s.Length || !char.IsLowSurrogate(s[i])) return true; } else if (char.IsLowSurrogate(s[i])) return true;
        return false;
    }

    private static bool HasAnyUpperKey(IReadOnlyDictionary<string, JsonElement> d) {
        foreach (var k in d.Keys) if (k.AsSpan().ContainsAnyInRange('A', 'Z')) return true;
        return false;
    }

    private static List<(string Key, JsonElement Val)> DedupeJsonProps(IReadOnlyDictionary<string, JsonElement> d) {
        List<(string Key, JsonElement Val)> list = new(d.Count);
        Dictionary<string, int> idx = new(d.Count, CiCmp);
        foreach (var (k, v) in d) if (v.ValueKind is not (JK.Null or JK.Undefined)) UpsertIndexed(list, idx, k, v);
        return list;
    }

    private static List<(string Key, JsonElement Val)> DedupeJsonProps(JsonElement obj) {
        List<(string Key, JsonElement Val)> list = [];
        Dictionary<string, int>? idx = null;
        foreach (var m in obj.EnumerateObject()) {
            if (m.Value.ValueKind is JK.Null or JK.Undefined) continue;
            if (idx == null && list.Count < 8) {
                var hit = -1;
                for (var i = 0; i < list.Count; i++)
                    if (EqI(list[i].Key, m.Name)) { hit = i; break; }
                if (hit >= 0) list[hit] = (m.Name, m.Value); else list.Add((m.Name, m.Value));
            } else {
                if (idx == null) {
                    idx = new(list.Count + 4, CiCmp);
                    for (var i = 0; i < list.Count; i++) idx[list[i].Key] = i;
                }
                UpsertIndexed(list, idx, m.Name, m.Value);
            }
        }
        return list;
    }

    private static void UpsertIndexed<T>(List<(string Key, T Val)> list, Dictionary<string, int> idx, string k, T v) {
        if (idx.TryGetValue(k, out var ex)) list[ex] = (k, v);
        else { idx[k] = list.Count; list.Add((k, v)); }
    }

    // --- Node Compatibility & Normalization ---
    public const string InternalDialPrefix = "__dart_dial__";

    public static string StripInternalDialPrefix(string name) =>
        name.StartsWith(InternalDialPrefix, Ord) ? name[InternalDialPrefix.Length..] : name;

    public static string[] GetHaloFeatureTags(ProxyNode n) {
        var hf = NormalizeHaloFlow(ExtractNodeStr(n, "flow", n.Flow));
        var hn = NormalizeHaloNetwork(ExtractNodeStr(n, "network", n.Network), hf);
        var hu = ExtractNodeBool(n, "udp", n.Udp ?? true) ? ExtractHaloUdpRelayMode(n) : "auto";
        List<string> tags = [hn.ToUpperInvariant()];
        if (hf == "halo-cdn") tags.Add("CDN");
        else if (hf == "halo-splice" && hn != "tcp") tags.Add("SPLICE");
        if (hu == "quic") tags.Add("UDP-QUIC");
        else if (hu == "stream" && hn is not ("h2" or "tcp")) tags.Add("UDP-STREAM");
        return [.. tags];
    }
    public static string GenerateHaloKey() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static string FormatCompatibilityReason(string? reason, bool isEn) =>
        NodeDropDiagnostics.FormatCompatibilityReason(reason, isEn);

    public static string FormatCompatibilityReasonSummary(IEnumerable<string> reasons, bool isEn) =>
        reasons.Where(static r => !string.IsNullOrWhiteSpace(r))
            .Select(r => FormatCompatibilityReason(r, isEn)).Distinct(CiCmp).ToList() is { Count: > 0 } l
                ? string.Join(isEn ? ", " : "、", l) : (isEn ? "unsupported protocol" : "暂不支持的协议");

    private static bool CanEmitNode(ProxyNode n) =>
        !string.IsNullOrWhiteSpace(n.Server) && n.Port is >= 1 and <= 65535 && NormalizeProxyType(n) is var t
        && SupportedProxyTypes.Contains(t) && (n.RawProxy is { Count: > 0 } || t is not ("direct" or "reject" or "reject-drop"));

    // --- Build Orchestration ---
    private sealed record RoutingContext(
        List<PolicyGroup> PreparedGroups, Dictionary<string, string> EffectiveOverrides, HashSet<string> AvailableTargets,
        Dictionary<string, RuleProviderDef> RuleProviders, HashSet<string> AvailableRuleProviders,
        bool ForceProxy = false, Dictionary<string, string>? SourceTerm = null);

    private static RoutingContext PrepareRoutingContext(
        HydratedSubscription prof, AppSettings s, IReadOnlyList<string> proxyNames, IReadOnlyList<string> provNames,
        List<PolicyGroup>? prePrep = null, Dictionary<string, string>? preOv = null,
        bool forceProxy = false, Dictionary<string, string>? sourceTerm = null) {
        var prep = prePrep ?? PolicyGroupNormalizer.PrepareSourcePolicyGroups(s.UseBuiltinRules ? [] : prof.PolicyGroups, proxyNames, provNames);
        var ov = preOv ?? BuildEffectiveOverrides(prep, s.RuleOverrides, s.UseBuiltinRules ? null : prof.ClashRules, prof.Name);
        HashSet<string> tgts = new(proxyNames.Count + prep.Count + 4, OrdCmp) {
            AppConstants.AutoGroup, AppConstants.SmartGroup, AppConstants.FallbackGroup
        };
        tgts.UnionWith(proxyNames);
        foreach (var g in prep) tgts.Add(g.Name);
        var rp = s.UseBuiltinRules ? new(OrdCmp) : NormalizeRuleProviders(prof.ClashRuleProviders, ov, tgts, forceProxy, sourceTerm);
        return new(prep, ov, tgts, rp, rp.Keys.ToHashSet(OrdCmp), forceProxy, sourceTerm);
    }

    private sealed record ChainResolution(
        Dictionary<string, List<string>> ValidPrefixes, HashSet<string> UsesFallback, HashSet<string> TransitGroups);

    private static ChainResolution ResolveChainedCandidates(
        IReadOnlyList<(ProxyNode Node, string EffectiveName, string? Dialer)> candidates,
        IReadOnlyList<PolicyGroup> prepGroups, IReadOnlyDictionary<string, string>? overrides,
        bool hasTransitPool, bool hasSmartPool, bool hasFallbackPool) {
        HashSet<string> directSet = new(OrdCmp), usesFb = new(OrdCmp), transitGroups = new(OrdCmp);
        Dictionary<string, string> chainedDialers = new(OrdCmp);
        foreach (var (_, eff, dp) in candidates) {
            if (dp == null) directSet.Add(eff);
            else chainedDialers[eff] = dp;
        }
        if (chainedDialers.Count == 0) return new(new(OrdCmp), usesFb, transitGroups);
        var groupMap = prepGroups.ToDictionary(static g => g.Name, OrdCmp);
        Dictionary<string, List<string>> validPrefixes = new(OrdCmp);
        Dictionary<string, int> state = new(OrdCmp); // 1=visiting, 2=valid, -1=invalid

        bool ValidateTransitGroup(string gName, string forbiddenNode, HashSet<string> collected) {
            if (!groupMap.TryGetValue(gName, out var root)) return false;
            bool BlockedOv(string n) => overrides != null && overrides.TryGetValue(n, out var ov) && ov is "reject" or "proxy";
            if (BlockedOv(gName)) return false;
            HashSet<string> visiting = new(OrdCmp), visited = new(OrdCmp);
            bool Dfs(PolicyGroup g) {
                bool Leave(bool ok) { visiting.Remove(g.Name); return ok; }
                if (!visiting.Add(g.Name)) return false;
                if (BlockedOv(g.Name)) return Leave(false);
                bool hasTerm = g.Providers is { Count: > 0 }
                    || ((g.IncludeAll == true || g.IncludeAllProxies == true || g.IncludeAllProviders == true) && hasTransitPool);
                foreach (var m in g.Members) {
                    if (Eq(m, forbiddenNode) || chainedDialers.ContainsKey(m) || Eq(m, AC.ProxyGroup) || Eq(m, AC.GlobalGroup)) {
                        if (g.Type != "select") return Leave(false);
                        continue;
                    }
                    if (directSet.Contains(m) || (hasTransitPool && m is AC.AutoGroup or AC.SmartGroup or AC.FallbackGroup)) {
                        hasTerm = true; continue;
                    }
                    if (groupMap.TryGetValue(m, out var ch) && (visited.Contains(ch.Name) || Dfs(ch))) hasTerm = true;
                    else if (g.Type == "relay") return Leave(false);
                }
                if (!Leave(hasTerm)) return false;
                visited.Add(g.Name); collected.Add(g.Name);
                return true;
            }
            return Dfs(root);
        }

        bool ResolveNode(string name) {
            if (state.TryGetValue(name, out var st)) return st == 2;
            state[name] = 1;
            var target = NormalizeDialerTargetToken(chainedDialers[name]);
            List<string>? prefix = null;
            bool fb = false;
            HashSet<string>? grpDeps = null;
            if (Eq(target, AC.AutoGroup)) { if (hasTransitPool) prefix = [AC.AutoGroup]; } else if (Eq(target, AC.SmartGroup)) { if (hasSmartPool) prefix = [AC.SmartGroup]; } else if (Eq(target, AC.FallbackGroup)) { if (hasFallbackPool) (prefix, fb) = ([AC.FallbackGroup], true); } else if (directSet.Contains(target)) prefix = [target];
            else if (chainedDialers.ContainsKey(target)) {
                if (ResolveNode(target) && validPrefixes.TryGetValue(target, out var sub) && sub.Count < 7)
                    (prefix, fb) = ([.. sub, target], usesFb.Contains(target));
            } else if (groupMap.ContainsKey(target)) {
                grpDeps = new(OrdCmp);
                if (ValidateTransitGroup(target, name, grpDeps)) prefix = [target];
            }
            if (prefix == null) { state[name] = -1; return false; }
            validPrefixes[name] = prefix;
            if (fb) usesFb.Add(name);
            if (grpDeps != null) transitGroups.UnionWith(grpDeps);
            state[name] = 2;
            return true;
        }
        foreach (var name in chainedDialers.Keys) ResolveNode(name);
        return new(validPrefixes, usesFb, transitGroups);
    }

    private static (List<(ProxyNode Node, string EffectiveName)> Direct, List<string> Routable, List<string> Smart)
        ExtractDirectPools(List<(ProxyNode Node, string EffectiveName, string? Dialer)> cands, IEnumerable<string>? smartRegions) {
        var direct = cands.Where(static c => c.Dialer == null).Select(static c => (c.Node, c.EffectiveName)).ToList();
        var rout = direct.Where(static e => !PolicyGroupNormalizer.IsInfoPseudoNodeName(e.EffectiveName)).ToList();
        if (rout.Count == 0) rout = direct;
        List<string> rNames = [.. rout.Select(static e => e.EffectiveName)];
        return (direct, rNames, NodeRegionDetector.FilterSmartRegionMembers([.. rout.Select(static e => e.Node)], rNames, smartRegions));
    }

    public static HashSet<string> FindInvalidChainedNodeNames(
        IReadOnlyList<ProxyNode> nodes, IReadOnlyList<PolicyGroup>? policyGroups, bool hasProxyProviders,
        IReadOnlyList<string>? smartRegions = null, bool useBuiltinRules = false) {
        HashSet<string> invalid = new(OrdCmp);
        if (nodes.Count == 0 || !nodes.Any(HasDialerProxy)) return invalid;
        List<(ProxyNode Node, string EffectiveName, string? Dialer)> cands = new(nodes.Count);
        HashSet<string> used = new(nodes.Count, OrdCmp);
        Dictionary<string, int> nextSfx = new(nodes.Count, OrdCmp);
        foreach (var n in nodes) {
            if (IsNodeSupported(n, out _) && CanEmitNode(n)) {
                var effName = AllocateUniqueNodeName(string.IsNullOrWhiteSpace(n.Name) ? "node" : n.Name, used, nextSfx);
                cands.Add((n, effName, ExtractDialerProxy(n)));
            }
        }
        var (_, rNames, sNames) = ExtractDirectPools(cands, smartRegions);
        var prep = PolicyGroupNormalizer.PrepareSourcePolicyGroups(useBuiltinRules || policyGroups == null ? [] : policyGroups,
            [.. cands.Select(static c => c.EffectiveName)], hasProxyProviders ? ["__prov__"] : []);
        var res = ResolveChainedCandidates(cands, prep, null,
            rNames.Count > 0 || hasProxyProviders, sNames.Count > 0 || hasProxyProviders, rNames.Count > 0 || hasProxyProviders);
        foreach (var (node, eff, dp) in cands) {
            if (dp == null || res.ValidPrefixes.ContainsKey(eff)) continue;
            invalid.Add(eff);
            if (!string.IsNullOrEmpty(node.Name)) invalid.Add(node.Name);
        }
        return invalid;
    }

    public static BuiltCoreConfig Build(HydratedSubscription profile, CoreConfigBuildOptions options) {
        var s = options.Settings;
        var cands = new List<(ProxyNode Node, string EffectiveName, string? Dialer)>(profile.Nodes.Count);
        int dropped = 0, incompat = 0;
        var dropDiag = new NodeDropDiagnostics { Source = "activation" };
        HashSet<string> incompatReasons = new(OrdCmp), used = new(profile.Nodes.Count, OrdCmp);
        Dictionary<string, int> nextSfx = new(profile.Nodes.Count, OrdCmp);
        for (var i = 0; i < profile.Nodes.Count; i++) {
            var n = profile.Nodes[i];
            if (!IsNodeSupported(n, out var r, options.SupportsHalo)) {
                dropped++; incompat++;
                var reasonCode = string.IsNullOrEmpty(r) ? "unsupported" : r;
                if (!string.IsNullOrEmpty(r)) incompatReasons.Add(r);
                dropDiag.Record(i + 1, string.IsNullOrWhiteSpace(n.Name) ? $"{n.Server}:{n.Port}" : n.Name, reasonCode);
            } else if (!CanEmitNode(n)) {
                dropped++;
                dropDiag.Record(i + 1, string.IsNullOrWhiteSpace(n.Name) ? $"{n.Server}:{n.Port}" : n.Name, "unemittable-node");
            } else {
                var effName = AllocateUniqueNodeName(string.IsNullOrWhiteSpace(n.Name) ? "node" : n.Name, used, nextSfx);
                cands.Add((n, effName, ExtractDialerProxy(n)));
            }
        }
        var proxyProviders = ProxyProviderValidator.NormalizeProxyProviders(profile.ClashProxyProviders);
        var providerNames = proxyProviders.Keys.ToList();
        var (directEntries, routableNames, smartNames) = ExtractDirectPools(cands, s.SmartRegions);
        bool hasTransitPool = routableNames.Count > 0 || providerNames.Count > 0, hasSmartPool = smartNames.Count > 0 || providerNames.Count > 0;
        var allCandNames = cands.Select(static c => c.EffectiveName).ToList();
        var prePrep = PolicyGroupNormalizer.PrepareSourcePolicyGroups(
            s.UseBuiltinRules ? [] : profile.PolicyGroups, allCandNames, providerNames);
        var activeRules = s.UseBuiltinRules ? null : profile.ClashRules;
        var preOv = BuildEffectiveOverrides(prePrep, s.RuleOverrides, activeRules, profile.Name);
        var chainRes = ResolveChainedCandidates(cands, prePrep, preOv, hasTransitPool, hasSmartPool,
            hasTransitPool || profile.FallbackNodes is { Count: > 0 });
        List<(ProxyNode Node, string EffectiveName)> fbEligible = [.. directEntries];
        foreach (var c in cands)
            if (c.Dialer != null && chainRes.ValidPrefixes.ContainsKey(c.EffectiveName) && !chainRes.UsesFallback.Contains(c.EffectiveName))
                fbEligible.Add((c.Node, c.EffectiveName));
        var customFb = ResolveCustomFallbackMembers(profile.FallbackNodes, fbEligible);
        if (!hasTransitPool && customFb.Count == 0 && chainRes.UsesFallback.Count > 0)
            foreach (var badFb in chainRes.UsesFallback) chainRes.ValidPrefixes.Remove(badFb);

        var entries = new List<(ProxyNode Node, string EffectiveName)>(cands.Count);
        HashSet<string> validChainedSet = new(OrdCmp);
        foreach (var c in cands) {
            if (c.Dialer == null) entries.Add((c.Node, c.EffectiveName));
            else if (chainRes.ValidPrefixes.ContainsKey(c.EffectiveName)) {
                entries.Add((c.Node, c.EffectiveName)); validChainedSet.Add(c.EffectiveName);
            } else {
                dropped++; incompat++;
                incompatReasons.Add("dialer-proxy-invalid");
                dropDiag.Record(cands.IndexOf(c) + 1, c.EffectiveName, "dialer-proxy-invalid");
            }
        }
        var proxyNames = entries.Select(static e => e.EffectiveName).ToList();
        if (proxyNames.Count == 0 && providerNames.Count == 0) {
            var isEn = EqI(s.Language, "en");
            var sum = incompat > 0 ? FormatCompatibilityReasonSummary(incompatReasons, isEn) : "";
            throw new InvalidOperationException(incompat == 0
                ? "No supported proxy nodes or proxy-providers are available in the active profile."
                : isEn ? $"All {incompat} node(s) in this profile use unsupported protocols, ciphers, or transit proxies ({sum})."
                : $"当前配置中的全部 {incompat} 个节点使用了暂不支持的协议、加密方式或无效前置代理（{sum}）。");
        }
        List<string> pm = [AC.AutoGroup, AC.SmartGroup, AC.FallbackGroup, .. proxyNames, "DIRECT"];
        var defProxy = options.Selected is { Length: > 0 } sel && (pm.Contains(sel, OrdCmp) || EqI(sel, "direct"))
            ? (EqI(sel, "direct") ? "DIRECT" : sel) : AC.AutoGroup;
        var localTakeover = !s.UseBuiltinRules && profile.ClashRules.Count > 0
            && defProxy is not (AC.AutoGroup or AC.SmartGroup or AC.FallbackGroup or "DIRECT")
            && entries.Any(e => !string.IsNullOrEmpty(e.Node.CustomNodeId) && Eq(e.EffectiveName, defProxy));
        List<string> publicRoutableNames;
        if (validChainedSet.Count == 0) {
            publicRoutableNames = routableNames;
        } else {
            var publicRout = entries.Where(static e => !PolicyGroupNormalizer.IsInfoPseudoNodeName(e.EffectiveName)).ToList();
            if (publicRout.Count == 0) publicRout = entries;
            publicRoutableNames = [.. publicRout.Select(static e => e.EffectiveName)];
        }
        var (fbNames, fbProviders) = customFb.Count > 0 ? (customFb, (IReadOnlyList<string>)[]) : (routableNames, providerNames);
        var prepGroups = entries.Count == cands.Count ? prePrep
            : PolicyGroupNormalizer.PrepareSourcePolicyGroups(s.UseBuiltinRules ? [] : profile.PolicyGroups, proxyNames, providerNames);
        var inferredModes = PolicyGroupNormalizer.InferRuleGroupModes(prepGroups, activeRules, profile.Name);
        var effOv = entries.Count == cands.Count ? preOv
            : BuildEffectiveOverrides(prepGroups, s.RuleOverrides, activeRules, profile.Name, inferredModes);
        var mergeOverlay = options.ProfileMergeOverlay;
        if (mergeOverlay?.OverrideGroupNames is { Count: > 0 } ovGroups) {
            foreach (var og in ovGroups)
                if (s.RuleOverrides == null || !s.RuleOverrides.ContainsKey(og))
                    effOv.Remove(og);
        }
        var sourceGroups = PolicyGroupNormalizer.ApplySourceGroupSelections(
            prepGroups, proxyNames, s.RuleGroupSelections, chainRes.TransitGroups, validChainedSet, inferredModes);
        Dictionary<string, string>? sourceTerm = null;
        if (localTakeover)
            foreach (var sg in sourceGroups)
                if (sg.Type == "select" && sg.Default is "direct" or "reject")
                    (sourceTerm ??= new(OrdCmp))[sg.Name] = sg.Default == "direct" ? "DIRECT" : "REJECT";
        var routing = PrepareRoutingContext(profile, s, proxyNames, providerNames, prepGroups, effOv, localTakeover, sourceTerm);
        Dictionary<string, string> rawDialNames = new(validChainedSet.Count, OrdCmp);
        foreach (var e in entries)
            if (validChainedSet.Contains(e.EffectiveName))
                rawDialNames[e.EffectiveName] = AllocateUniqueNodeName($"{InternalDialPrefix}{e.EffectiveName}", used, nextSfx);
        List<(string Name, IReadOnlyList<string> Hops)> synthRelays = new(validChainedSet.Count);
        foreach (var e in entries) {
            if (!validChainedSet.Contains(e.EffectiveName)) continue;
            var pref = chainRes.ValidPrefixes[e.EffectiveName];
            var hops = new List<string>(pref.Count + 1);
            foreach (var h in pref) hops.Add(rawDialNames.TryGetValue(h, out var rh) ? rh : h);
            hops.Add(rawDialNames[e.EffectiveName]);
            synthRelays.Add((e.EffectiveName, hops));
        }
        var mainOverlay = string.IsNullOrWhiteSpace(s.MainConfigYaml) ? null : TryParseMainConfigOverlay(s.MainConfigYaml);
        var latencyUrl = string.IsNullOrWhiteSpace(s.TestUrl) ? AC.DefaultTestUrl : s.TestUrl.Trim();
        IReadOnlyList<string>? extraPrependRules = mainOverlay?.PrependRules;
        IReadOnlyList<string>? extraAppendRules = mainOverlay?.AppendRules;
        if (s.UseBuiltinRules && mergeOverlay != null) {
            if (mergeOverlay.PrependRules is { Count: > 0 })
                extraPrependRules = extraPrependRules is { Count: > 0 }
                    ? [.. mergeOverlay.PrependRules, .. extraPrependRules] : mergeOverlay.PrependRules;
            if (mergeOverlay.AppendRules is { Count: > 0 })
                extraAppendRules = extraAppendRules is { Count: > 0 }
                    ? [.. extraAppendRules, .. mergeOverlay.AppendRules] : mergeOverlay.AppendRules;
        }
        var (rules, hasProc) = AssembleRules(s, options.HasGeoData, options.ExtraRules, s.UseBuiltinRules ? [] : profile.ClashRules,
            routing.EffectiveOverrides, routing.AvailableRuleProviders, routing.AvailableTargets, localTakeover, sourceTerm,
            extraPrependRules, extraAppendRules);
        var ipv6 = s.EnableIpv6 && (!options.SupportsProxyIpVersion || !EqI(s.DnsStrategy, "ipv4_only"));
        var tunInet4 = !string.IsNullOrWhiteSpace(options.TunInet4Cidr) ? options.TunInet4Cidr.Trim() : "198.18.0.1/30";
        var fakeIpRange = !string.IsNullOrWhiteSpace(options.FakeIpRange) ? options.FakeIpRange.Trim() : "198.18.0.1/16";
        var outIpVer = !options.SupportsProxyIpVersion ? null
            : EqI(s.DnsStrategy, "ipv4_only") ? "ipv4" : !ipv6 ? null : s.DnsStrategy.ToLowerInvariant() switch {
                "prefer_ipv6" => "ipv6-prefer",
                "ipv6_only" => "ipv6",
                "prefer_ipv4" => "ipv4-prefer",
                _ => null
            };

        var estCap = 8192 + entries.Count * 240 + rules.Count * 50;
        using var buf = new PooledBufferWriter<char>(estCap);
        var w = new YamlWriter(buf);
        var mode = s.ClashMode is "global" or "direct" ? s.ClashMode : "rule";
        var bindAddr = AC.NormalizeBindAddress(s.BindAddress);
        void EmitMergedSniffer(YamlWriter writer, JsonElement? mainSniffer) {
            if (mergeOverlay?.Sniffer is { ValueKind: JK.Object } ovSniffer) {
                if (mainSniffer is { ValueKind: JK.Object } ms) {
                    writer.JsonProp("sniffer", DeepMergeJsonObjects(ms, ovSniffer));
                } else {
                    using var tmpBuf = new PooledBufferWriter<byte>(1024);
                    using (var jw = new Utf8JsonWriter(tmpBuf)) WriteDefaultSnifferJson(jw, s);
                    using var baseSniffDoc = JsonDocument.Parse(tmpBuf.WrittenMemory);
                    writer.JsonProp("sniffer", DeepMergeJsonObjects(baseSniffDoc.RootElement, ovSniffer));
                }
            } else if (mainSniffer is { ValueKind: JK.Object } ms) {
                writer.JsonProp("sniffer", ms);
            } else {
                WriteDefaultSnifferSection(writer, s);
            }
        }
        void EmitMergedDns(YamlWriter writer, JsonElement? mainDns, IReadOnlyDictionary<string, List<string>>? effHosts) {
            if (mergeOverlay?.Dns is { ValueKind: JK.Object } ovDns) {
                if (mainDns is { ValueKind: JK.Object } md) {
                    writer.JsonProp("dns", DeepMergeJsonObjects(md, ovDns));
                } else {
                    using var tmpBuf = new PooledBufferWriter<byte>(2048);
                    using (var jw = new Utf8JsonWriter(tmpBuf)) {
                        BuildDnsSection(null, s, ipv6, fakeIpRange, options.HasGeoData, s.UseProfileDns ? profile.ClashDns : null,
                            effHosts, [.. directEntries.Select(static e => e.Node)], proxyProviders.Count > 0, routing, jsonWriter: jw);
                    }
                    using var baseDnsDoc = JsonDocument.Parse(tmpBuf.WrittenMemory);
                    writer.JsonProp("dns", DeepMergeJsonObjects(baseDnsDoc.RootElement, ovDns));
                }
            } else if (mainDns is { ValueKind: JK.Object } md) {
                writer.JsonProp("dns", md);
            } else {
                BuildDnsSection(buf, s, ipv6, fakeIpRange, options.HasGeoData, s.UseProfileDns ? profile.ClashDns : null,
                    effHosts, [.. directEntries.Select(static e => e.Node)], proxyProviders.Count > 0, routing);
            }
        }
        if (mainOverlay == null) {
            w.Raw(string.Create(Inv,
                $"mixed-port: {s.MixedPort}\nallow-lan: {(s.AllowLan ? "true" : "false")}\nbind-address: '{bindAddr}'\n" +
                $"mode: {mode}\nlog-level: {AC.ToKernelLogLevel(s.LogLevel)}\n" +
                $"ipv6: {(ipv6 ? "true" : "false")}\nfind-process-mode: {(hasProc ? "strict" : "'off'")}\n{StaticCoreDefaultsYaml}"));
            w.Prop("external-controller", $"127.0.0.1:{s.ClashApiPort}");
            w.Opt("secret", options.ClashApiSecret);
            if (mergeOverlay?.Sniffer is { ValueKind: JK.Object }) {
                w.Raw(StaticProfileYaml);
                EmitMergedSniffer(w, null);
            } else {
                WriteProfileAndSnifferSection(w, s);
            }
            if (s.EnableTun) WriteTunSection(w, tunInet4, ipv6, s,
                emitStrictRoute: options.SupportsTunStrictRoute,
                emitAutoDetectInterface: options.SupportsTunAutoDetectInterface);
            var profileHosts = s.UseProfileDns ? profile.ClashHosts : null;
            var effectiveHosts = MergeMainConfigHosts(profileHosts, mergeOverlay?.Hosts);
            if (effectiveHosts is { Count: > 0 }) WriteHostsSection(w, effectiveHosts);
            EmitMergedDns(w, null, effectiveHosts);
        } else {
            WriteMainConfigHeaderAndCustomKeys(w, s, mode, ipv6, hasProc, options.ClashApiSecret, mainOverlay);
            if (mainOverlay.Profile is { ValueKind: JK.Object } profEl) w.JsonProp("profile", profEl);
            else w.Raw(StaticProfileYaml);
            EmitMergedSniffer(w, mainOverlay.Sniffer);
            if (s.EnableTun) WriteTunSection(w, tunInet4, ipv6, s, mainOverlay.CustomDnsHijack, mainOverlay.ExtraTunProps,
                options.SupportsTunStrictRoute, options.SupportsTunAutoDetectInterface);
            var profileHosts = s.UseProfileDns ? profile.ClashHosts : null;
            var effectiveHosts = MergeMainConfigHosts(MergeMainConfigHosts(profileHosts, mainOverlay.Hosts), mergeOverlay?.Hosts);
            if (effectiveHosts is { Count: > 0 }) WriteHostsSection(w, effectiveHosts);
            EmitMergedDns(w, mainOverlay.Dns, effectiveHosts);
        }
        if (entries.Count == 0) {
            w.Raw("proxies: []\n");
        } else {
            var pw = w.Sub("proxies");
            foreach (var (node, eff) in entries)
                WriteProxyEntry(pw, node, rawDialNames.TryGetValue(eff, out var rawName) ? rawName : eff, outIpVer);
        }
        if (proxyProviders.Count > 0) {
            var pp = w.Sub("proxy-providers");
            foreach (var (name, def) in proxyProviders) pp.Sub(name).JsonDict(def);
        }
        WriteProxyGroupsSection(w.Sub("proxy-groups"), [defProxy, .. pm.Where(m => !Eq(m, defProxy))], routableNames, smartNames,
            fbNames, providerNames, fbProviders, sourceGroups, synthRelays, publicRoutableNames, chainRes.TransitGroups,
            validChainedSet, latencyUrl, s.SmartMode, options.KernelSmart, options.KernelSmartMode);
        if (routing.RuleProviders.Count > 0) {
            var rpw = w.Sub("rule-providers");
            foreach (var (name, rp) in routing.RuleProviders) {
                var e = rpw.Sub(name);
                e.Opts(("type", rp.Type), ("behavior", rp.Behavior), ("url", rp.Url), ("format", rp.Format), ("path", rp.Path));
                e.Opt("interval", rp.Interval);
                e.Opt("proxy", rp.Proxy);
            }
        }
        if (rules.Count == 0) w.Raw("rules: []\n");
        else w.WriteRulesBatch(rules);
        return new() {
            Yaml = new string(buf.WrittenSpan), GeneratedNodes = entries.Count, DroppedNodes = dropped,
            IncompatibleNodes = incompat, IncompatibleReasons = [.. incompatReasons.OrderBy(static r => r, OrdCmp)],
            DropDiagnostics = dropDiag.HasDrops ? dropDiag : null,
            GeneratedRules = rules.Count, Rules = rules, ExpandedGroups = sourceGroups,
            EffectiveOverrides = routing.EffectiveOverrides, LocalNodeTakeover = localTakeover
        };
    }

    // --- Section Emitters ---
    private static void WriteHostsSection(YamlWriter w, IReadOnlyDictionary<string, List<string>> hosts) {
        List<(string Key, List<string> Values)> deduped = [];
        Dictionary<string, int> idx = new(CiCmp);
        foreach (var (rk, rv) in hosts)
            if (deduped.Count < 4096 && CleanToken(rk, 512) is { } k && rv is { Count: > 0 }
                && DistinctTrim(rv.Select(static v => CleanToken(v))) is { Count: > 0 } c)
                UpsertIndexed(deduped, idx, k, c);
        if (deduped.Count == 0) return;
        var hw = w.Sub("hosts");
        foreach (var (k, v) in deduped) {
            if (v.Count == 1) hw.Prop(k, v[0]);
            else hw.Seq(k, v);
        }
    }

    private static string ToFakeIpFilterToken(string d) =>
        d.StartsWith("+.", Ord) || d.StartsWith("*.", Ord) || d.Contains('*') ? d : d.StartsWith('.') ? $"+{d}" : $"+.{d}";

    private static void WriteProfileAndSnifferSection(YamlWriter w, AppSettings s) {
        if (!s.EnableTun || (s.TunBypassLan && s.TunBypassCidrs.Count == 0 && s.TunBypassDomains.Count == 0)) {
            w.Raw(StaticProfileAndSnifferYaml);
            return;
        }
        w.Raw(StaticProfileYaml);
        WriteDefaultSnifferSection(w, s);
    }

    private static void WriteDefaultSnifferSection(YamlWriter w, AppSettings s) {
        if (!s.EnableTun || (s.TunBypassLan && s.TunBypassCidrs.Count == 0 && s.TunBypassDomains.Count == 0)) {
            w.Raw(StaticSnifferYaml);
            return;
        }
        w.Raw(StaticSnifferHeadYaml);
        foreach (var d in ModelNormalizers.NormalizeTunBypassDomains(s.TunBypassDomains)) {
            w.Raw("    - ");
            w.WriteScalar(ToFakeIpFilterToken(d));
            w.Raw("\n");
        }
        var skipBase = s.TunBypassLan ? FullSkipCidrs : LoopbackSkipCidrs;
        w.Indented().Seq("skip-dst-address", DistinctTrim(skipBase.Concat(ModelNormalizers.NormalizeTunBypassCidrs(s.TunBypassCidrs))));
    }

    private static void WriteDefaultSnifferJson(Utf8JsonWriter jw, AppSettings s) {
        jw.WriteStartObject();
        jw.WriteBoolean("enable", true);
        jw.WriteBoolean("force-dns-mapping", true);
        jw.WriteBoolean("parse-pure-ip", true);
        jw.WriteBoolean("override-destination", true);
        jw.WriteStartObject("sniff");
        jw.WriteStartObject("HTTP");
        jw.WriteStartArray("ports");
        jw.WriteNumberValue(80);
        jw.WriteStringValue("8080-8880");
        jw.WriteEndArray();
        jw.WriteBoolean("override-destination", true);
        jw.WriteEndObject();
        jw.WriteStartObject("TLS");
        jw.WriteStartArray("ports");
        jw.WriteNumberValue(443);
        jw.WriteNumberValue(8443);
        jw.WriteEndArray();
        jw.WriteEndObject();
        jw.WriteStartObject("QUIC");
        jw.WriteStartArray("ports");
        jw.WriteNumberValue(443);
        jw.WriteNumberValue(8443);
        jw.WriteEndArray();
        jw.WriteEndObject();
        jw.WriteEndObject();

        var isDefault = !s.EnableTun || (s.TunBypassLan && s.TunBypassCidrs.Count == 0 && s.TunBypassDomains.Count == 0);
        jw.WriteStartArray("skip-domain");
        jw.WriteStringValue("Mijia Cloud");
        jw.WriteStringValue("+.push.apple.com");
        if (!isDefault) {
            foreach (var d in ModelNormalizers.NormalizeTunBypassDomains(s.TunBypassDomains))
                jw.WriteStringValue(ToFakeIpFilterToken(d));
        }
        jw.WriteEndArray();

        jw.WriteStartArray("skip-dst-address");
        if (isDefault) {
            foreach (var c in FullSkipCidrs) jw.WriteStringValue(c);
        } else {
            var skipBase = s.TunBypassLan ? FullSkipCidrs : LoopbackSkipCidrs;
            foreach (var c in DistinctTrim(skipBase.Concat(ModelNormalizers.NormalizeTunBypassCidrs(s.TunBypassCidrs))))
                jw.WriteStringValue(c);
        }
        jw.WriteEndArray();
        jw.WriteEndObject();
    }

    private static void WriteTunSection(
        YamlWriter w, string inet4, bool ipv6, AppSettings s,
        IReadOnlyList<string>? customDnsHijack = null, IReadOnlyList<(string Key, JsonElement Val)>? extraTunProps = null,
        bool emitStrictRoute = true, bool emitAutoDetectInterface = true) {
        var tw = w.Sub("tun");
        tw.Raw(string.Create(Inv, $"  enable: true\n  device: {AC.TunDeviceName}\n  stack: {AC.NormalizeTunStack(s.TunStack)}\n" +
            $"  mtu: {AC.NormalizeTunMtu(s.TunMtu)}\n"));
        tw.Seq("inet4-address", [inet4]);
        if (ipv6) tw.Seq("inet6-address", ["fdfe:dcba:9876::1/126"]);
        tw.Raw($"  auto-route: {(s.TunAutoRoute ? "true" : "false")}\n");
        if (emitStrictRoute) tw.Raw($"  strict-route: {(s.TunStrictRoute ? "true" : "false")}\n");
        if (emitAutoDetectInterface) tw.Raw($"  auto-detect-interface: {(s.TunAutoDetectInterface ? "true" : "false")}\n");
        if (!s.TunDnsHijack) tw.Raw("  dns-hijack: []\n");
        else if (customDnsHijack is { Count: > 0 }) tw.Seq("dns-hijack", customDnsHijack);
        else tw.Raw("  dns-hijack:\n    - 'any:53'\n    - 'tcp://any:53'\n");
        if (extraTunProps is { Count: > 0 })
            foreach (var (k, v) in extraTunProps) tw.JsonProp(k, v);
    }

    private static void WriteProxyEntry(YamlWriter proxiesW, ProxyNode n, string effectiveName, string? outIpVer) {
        static int? Dur(string? s) => AppConstants.ParseDurationSeconds(s);
        var t = NormalizeProxyType(n);
        var p = proxiesW.SeqObj("name", effectiveName);
        if (n.RawProxy is { Count: > 0 }) {
            var hasRel = t == "vless" && TryReadReality(n, out _, out _, out _);
            var forceTls = EqI(ExtractNodeStr(n, "type", n.Type), "https") || hasRel;
            p.Prop("type", t); p.Prop("server", n.Server);
            p.Prop("port", n.Port);
            bool hasRelOpts = false, hasFp = false, hasIp = false, hasHaloUdp = false;
            void EmitProp(YamlWriter pw, string k, JsonElement v) {
                if (v.ValueKind is JK.Null or JK.Undefined || (v.ValueKind == JK.String && string.IsNullOrEmpty(v.GetString()))) return;
                if (k.Length is 3 or 4 or 6 or 12 && (EqI(k, "name") || EqI(k, "type") || EqI(k, "server") || EqI(k, "port")
                    || EqI(k, "dialer-proxy") || EqI(k, "detour") || (forceTls && EqI(k, "tls"))))
                    return;
                if (t == "vless" && !hasRel && k.Length == 12 && EqI(k, "reality-opts")) return;
                if (k.Length == 15 && EqI(k, "packet-encoding")) {
                    if (v.ValueKind == JK.String) pw.Opt("packet-encoding", NormalizePacketEncodingValue(v.GetString()));
                    return;
                }
                if (t == "anytls" && k.Length is 27 or 20 && (EqI(k, "idle-session-check-interval") || EqI(k, "idle-session-timeout"))) {
                    if (v.ValueKind is JK.String or JK.Number && Dur(ClashYamlParser.ScalarStr(v)) is > 0 and var sv)
                        pw.Prop(k.Length == 27 ? "idle-session-check-interval" : "idle-session-timeout", sv);
                    return;
                }
                if (t == "halo") {
                    if (EqI(k, "password") || EqI(k, "obfs-password")) {
                        if (ClashYamlParser.ScalarStr(v) is { Length: > 0 } qv) pw.PropQuoted(k, qv);
                        return;
                    }
                    if (EqI(k, "flow") && v.ValueKind == JK.String) { pw.Prop("flow", NormalizeHaloFlow(v.GetString())); return; }
                    if (EqI(k, "network") && v.ValueKind == JK.String) {
                        pw.Prop("network", NormalizeHaloNetwork(v.GetString(), ExtractNodeStr(n, "flow", n.Flow))); return;
                    }
                    if (EqI(k, "udp-relay-mode") && v.ValueKind == JK.String) {
                        hasHaloUdp = true;
                        pw.Prop("udp-relay-mode", NormalizeHaloUdpRelayMode(v.GetString())); return;
                    }
                    if (EqI(k, "udp_relay_mode")) return;
                    if (EqI(k, "h2-opts") && !(v.ValueKind == JK.Object && v.TryGetProperty("path", out var pe)
                        && pe.ValueKind == JK.String && pe.GetString()?.Trim() is { Length: > 0 } rhp && rhp != "/"))
                        return;
                }
                if (k.Length == 12 && EqI(k, "reality-opts")) hasRelOpts = true;
                else if (k.Length == 18 && EqI(k, "client-fingerprint")) hasFp = true;
                else if (k.Length == 10 && EqI(k, "ip-version")) hasIp = true;
                pw.JsonProp(k, v);
            }
            if (!HasAnyUpperKey(n.RawProxy)) foreach (var (k, v) in n.RawProxy) EmitProp(p, k, v);
            else foreach (var (k, v) in DedupeJsonProps(n.RawProxy)) EmitProp(p, k, v);
            if (t == "halo" && !hasHaloUdp && !string.IsNullOrWhiteSpace(n.UdpRelayMode))
                p.Prop("udp-relay-mode", NormalizeHaloUdpRelayMode(n.UdpRelayMode));
            if (forceTls) p.Prop("tls", true);
            if (hasRelOpts && !hasFp) p.Prop("client-fingerprint", "chrome");
            if (!string.IsNullOrEmpty(outIpVer) && !hasIp) p.Prop("ip-version", outIpVer);
            return;
        }
        p.Prop("server", n.Server); p.Prop("port", n.Port);
        p.Prop("type", t);
        var needFp = false;
        switch (t) {
            case "ss":
                p.Opts(("cipher", n.Cipher), ("password", n.Password), ("plugin", n.Plugin));
                if (n.PluginOpts is { Count: > 0 }) p.Sub("plugin-opts").JsonDict(n.PluginOpts);
                p.Opt("udp", n.Udp);
                break;
            case "vmess":
                p.Opt("uuid", n.Uuid); p.Prop("alterId", n.AlterId ?? 0);
                p.Prop("cipher", Or(n.Cipher, "auto")); WriteTls(p, n, "servername", true, true, n.Tls == true);
                break;
            case "vless": {
                    var rel = !string.IsNullOrWhiteSpace(n.Reality?.PublicKey);
                    p.Opts(("uuid", n.Uuid), ("flow", n.Flow), ("packet-encoding", NormalizePacketEncodingValue(n.PacketEncoding)));
                    WriteTls(p, n, "servername", true, false, n.Tls == true || rel);
                    if (rel) {
                        p.Sub("reality-opts").Opts(("public-key", n.Reality!.PublicKey!.Trim()), ("short-id", n.Reality.ShortId?.Trim()));
                        needFp = string.IsNullOrEmpty(n.ClientFingerprint);
                    }
                    WriteTransport(p, n);
                    break;
                }
            case "trojan":
                p.Opt("password", n.Password); WriteTls(p, n, "sni", true, true);
                break;
            case "hysteria2":
                p.Opts(("password", n.Password), ("obfs", n.Obfs), ("obfs-password", n.ObfsPassword));
                WriteTls(p, n, "sni", false, false);
                p.Opts(("up", n.Up), ("down", n.Down));
                break;
            case "anytls":
                p.Opt("password", n.Password); WriteTls(p, n, "sni", true, false);
                p.Opt("idle-session-check-interval", Dur(n.IdleCheck)); p.Opt("idle-session-timeout", Dur(n.IdleTimeout));
                p.Opt("min-idle-session", n.MinIdleSession); p.Opt("udp", n.Udp);
                break;
            case "tuic":
                p.Opts(("uuid", n.Uuid), ("password", n.Password), ("congestion-controller", Or(n.CongestionControl, "bbr")),
                    ("udp-relay-mode", Or(n.UdpRelayMode, "native")));
                WriteTls(p, n, "sni", false, false);
                break;
            case "halo": {
                    var hf = NormalizeHaloFlow(n.Flow);
                    p.OptQuoted("password", n.Password); p.Opt("sni", n.Servername);
                    p.Prop("network", NormalizeHaloNetwork(n.Network, hf)); p.Prop("flow", hf);
                    p.Prop("udp-relay-mode", NormalizeHaloUdpRelayMode(n.UdpRelayMode));
                    if (n.Alpn is { Count: > 0 }) p.Seq("alpn", n.Alpn);
                    p.Opt("udp", n.Udp); p.Opt("skip-cert-verify", n.SkipCertVerify);
                    if (n.PortHopInterval is >= 0 and var phi) p.Prop("port-hop-interval", phi);
                    if (n.H2Opts?.Path?.Trim() is { Length: > 0 } hp && hp != "/") {
                        var h2 = p.Sub("h2-opts");
                        h2.Prop("path", hp);
                        if (n.H2Opts.Host is { Count: > 0 } hh) h2.Seq("host", hh);
                    }
                    if (!string.IsNullOrWhiteSpace(n.Obfs) && !string.IsNullOrWhiteSpace(n.ObfsPassword)) {
                        p.Prop("obfs", n.Obfs.Trim().ToLowerInvariant()); p.PropQuoted("obfs-password", n.ObfsPassword);
                    }
                    break;
                }
            case "socks5" or "http":
                p.Opts(("username", n.Username), ("password", n.Password));
                if (t == "socks5") p.Opt("udp", n.Udp);
                else {
                    p.Opt("tls", EqI(n.Type, "https") || n.Tls == true ? true : n.Tls);
                    p.Opt("sni", n.Servername); p.Opt("skip-cert-verify", n.SkipCertVerify);
                }
                break;
        }
        if (needFp) p.Prop("client-fingerprint", "chrome");
        p.Opt("ip-version", outIpVer);
    }

    private static void WriteTls(YamlWriter p, ProxyNode n, string sniKey, bool fp, bool transport, bool? tls = null) {
        p.Opt("tls", tls);
        p.Opt(sniKey, n.Servername);
        if (n.Alpn is { Count: > 0 }) p.Seq("alpn", n.Alpn);
        if (fp) p.Opt("client-fingerprint", n.ClientFingerprint);
        p.Opt("skip-cert-verify", n.SkipCertVerify);
        if (transport) WriteTransport(p, n);
    }

    private static void WriteTransport(YamlWriter p, ProxyNode n) {
        p.Prop("network", Or(n.Network, "tcp"));
        if (n.WsOpts != null) {
            var ws = p.Sub("ws-opts");
            ws.Prop("path", Or(n.WsOpts.Path, "/"));
            if (n.WsOpts.Headers is { Count: > 0 } hs) {
                var hw = ws.Sub("headers");
                foreach (var (k, v) in hs) hw.Prop(k, v);
            }
        }
        if (n.H2Opts != null) {
            var path = Or(n.H2Opts.Path, "/");
            var isHttp = EqI(n.Network, "http");
            var sub = p.Sub(isHttp ? "http-opts" : "h2-opts");
            if (isHttp) sub.Seq("path", [path]);
            else sub.Prop("path", path);
            if (n.H2Opts.Host is { Count: > 0 } h) {
                if (isHttp) sub.Sub("headers").Seq("Host", h);
                else sub.Seq("host", h);
            }
        }
        if (n.GrpcOpts is { ServiceName.Length: > 0 }) p.Sub("grpc-opts").Prop("grpc-service-name", n.GrpcOpts.ServiceName);
        p.Opt("udp", n.Udp);
    }

    private static void WriteProxyGroupsSection(
        YamlWriter pg, IReadOnlyList<string> manualProxies, IReadOnlyList<string> proxyNames, IReadOnlyList<string> smartNames,
        IReadOnlyList<string> fallbackNames, IReadOnlyList<string> providerNames, IReadOnlyList<string> fallbackProviders,
        IReadOnlyList<PolicyGroup> sourceGroups, IReadOnlyList<(string Name, IReadOnlyList<string> Hops)> synthRelays,
        IReadOnlyList<string> publicRoutableNames, IReadOnlySet<string> transitGroups, IReadOnlySet<string> chainedNames,
        string latencyUrl, string smartMode, bool kernelSmart, bool kernelSmartMode) {
        static YamlWriter Head(YamlWriter pg, string name, string type, IReadOnlyList<string>? proxies, IReadOnlyList<string>? prov) {
            var g = pg.SeqObj("name", name); g.Prop("type", type);
            if (proxies is { Count: > 0 }) g.Seq("proxies", proxies);
            if (prov is { Count: > 0 }) g.Seq("use", prov);
            return g;
        }
        static void Health(YamlWriter g, string url, int iv = 60, int to = 5000, bool lazy = true, int? maxFail = null) {
            g.Prop("url", url); g.Prop("interval", iv);
            g.Prop("timeout", to); g.Prop("lazy", lazy);
            g.Opt("max-failed-times", maxFail);
        }
        static (bool Ok, bool Exp, Regex? Rx) PrepRx(string? p) {
            if (string.IsNullOrEmpty(p)) return (false, false, null);
            try { return (true, HasUnsupportedRustRegexSyntax(p), new(p, RegexOptions.CultureInvariant, RxTimeout)); } catch { return (false, true, null); }
        }
        Head(pg, AC.ProxyGroup, "select", manualProxies, providerNames);
        Head(pg, AC.GlobalGroup, "select", [AC.ProxyGroup], null);
        Head(pg, AC.AutoGroup, "select", proxyNames, providerNames);
        var sm = Head(pg, AC.SmartGroup, kernelSmart ? "smart" : "select", smartNames, providerNames);
        if (kernelSmart) { Health(sm, latencyUrl); if (kernelSmartMode) sm.Prop("mode", smartMode); }
        Health(Head(pg, AC.FallbackGroup, "fallback", fallbackNames, fallbackProviders), latencyUrl, maxFail: 2);
        foreach (var (rName, rHops) in synthRelays) Head(pg, rName, "relay", rHops, null);
        var srcGrpSet = transitGroups.Count > 0 ? sourceGroups.Select(static s => s.Name).ToHashSet(OrdCmp) : null;
        foreach (var sg in sourceGroups) {
            var (fOk, fExp, fRx) = PrepRx(sg.Filter);
            var (eOk, eExp, eRx) = PrepRx(sg.ExcludeFilter);
            var isTr = transitGroups.Contains(sg.Name);
            var hasIncAll = sg.IncludeAll == true || sg.IncludeAllProxies == true;
            var needExp = fExp || eExp || (synthRelays.Count > 0 && hasIncAll);
            List<string> mapped = [.. sg.Members.Select(static m => m == "direct" ? "DIRECT" : m == "reject" ? "REJECT" : m)
                .Where(m => !isTr || (!Eq(m, AC.ProxyGroup) && !chainedNames.Contains(m)
                    && (srcGrpSet == null || !srcGrpSet.Contains(m) || transitGroups.Contains(m)))).Distinct(OrdCmp)];
            var incAllExp = needExp && hasIncAll;
            if (needExp) {
                var pool = isTr ? proxyNames : publicRoutableNames;
                mapped = [.. (incAllExp ? mapped.Concat(pool).Distinct(OrdCmp) : mapped).Where(c => {
                    try { return (fRx == null || fRx.IsMatch(c)) && (eRx == null || !eRx.IsMatch(c)); }
                    catch (RegexMatchTimeoutException) { return true; }
                })];
                if (mapped.Count == 0 && !(sg.Providers?.Count > 0) && sg.IncludeAllProviders != true) mapped.Add(AC.AutoGroup);
            }
            if (sg.Type == "select")
                foreach (var st in isTr ? (ReadOnlySpan<string>)["DIRECT", "REJECT"]
                    : (ReadOnlySpan<string>)[AC.ProxyGroup, "DIRECT", "REJECT"])
                    if (!mapped.Contains(st, OrdCmp)) mapped.Add(st);
            var g = Head(pg, sg.Name, sg.Type, mapped, sg.Providers);
            if (!incAllExp) {
                g.Opt("include-all", sg.IncludeAll == true ? true : null);
                g.Opt("include-all-proxies", sg.IncludeAllProxies == true ? true : null);
            }
            if ((incAllExp && sg.IncludeAll == true && providerNames.Count > 0) || sg.IncludeAllProviders == true)
                g.Prop("include-all-providers", true);
            g.Opts(("filter", !fExp && fOk ? sg.Filter : null), ("exclude-filter", !eExp && eOk ? sg.ExcludeFilter : null),
                ("exclude-type", sg.ExcludeType), ("expected-status", sg.ExpectedStatus),
                ("empty-fallback", sg.EmptyFallback), ("icon", sg.Icon));
            if (sg.DisableUdp == true) g.Prop("disable-udp", true);
            if (sg.Hidden == true) g.Prop("hidden", true);
            if (sg.Type is "select" or "relay") continue;
            Health(g, Or(sg.Url, latencyUrl), sg.Interval ?? 60, sg.Timeout ?? 5000, sg.Lazy ?? true, sg.MaxFailedTimes);
            if (sg.Type == "url-test") g.Opt("tolerance", sg.Tolerance);
            else if (sg.Type == "load-balance") g.Opt("strategy", sg.Strategy);
        }
    }

    // --- Unified Scoped DNS Engine ---
    private enum DnsPatternKind { Empty, Exact, Suffix, ExactOrSuffix, Wildcard }

    private static ReadOnlySpan<char> NormalizeDomainSpan(ReadOnlySpan<char> domain) => domain.Trim().TrimEnd('.');

    private static DnsPatternKind ClassifyDnsPattern(ReadOnlySpan<char> raw, out ReadOnlySpan<char> key, out int score) {
        var p = NormalizeDomainSpan(raw);
        if (p.IsEmpty) { key = default; score = 0; return DnsPatternKind.Empty; }
        if (p.StartsWith("+.", Ord)) { key = p[2..]; score = 1_000 + p.TrimStart(".*+").Length; return DnsPatternKind.ExactOrSuffix; }
        if (p.StartsWith("*.", Ord)) { key = p[2..]; score = 1_000 + p.TrimStart(".*+").Length; return DnsPatternKind.Suffix; }
        if (p[0] == '.') { key = p[1..]; score = 1_000 + p.TrimStart(".*+").Length; return DnsPatternKind.Suffix; }
        if (!p.Contains('*')) { key = p; score = 10_000 + p.Length; return DnsPatternKind.Exact; }
        key = p;
        score = 1_000 + p.TrimStart(".*+").Length;
        return DnsPatternKind.Wildcard;
    }

    private ref struct DomainSuffixEnumerator(ReadOnlySpan<char> domain) {
        private ReadOnlySpan<char> _rem = NormalizeDomainSpan(domain);
        public ReadOnlySpan<char> Current { get; private set; }
        public DomainSuffixEnumerator GetEnumerator() => this;
        public bool MoveNext() {
            var dot = _rem.IndexOf('.');
            if (dot < 0) return false;
            _rem = _rem[(dot + 1)..];
            if (_rem.IsEmpty) return false;
            Current = _rem;
            return true;
        }
    }

    private sealed class PolicyTable {
        private delegate bool EntryVisitor<TState>(ref TState state, int idx, int score);
        private delegate bool WildcardFilter<TState>(in TState state, int idx, int score);

        public readonly List<(string Key, string[] Parts, List<string> Servers)> Entries = [];
        private readonly Dictionary<string, int> _idx = new(OrdCmp);
        private readonly Dictionary<string, List<(int Idx, int Score)>> _exact = new(CiCmp);
        private readonly Dictionary<string, List<(int Idx, int Score)>> _suffix = new(CiCmp);
        private readonly List<(string Pattern, int Idx, int Score)> _wild = [];

        public void Set(string key, List<string> srvs, bool overwrite = true, string[]? preSplit = null) {
            if (_idx.TryGetValue(key, out var i)) { if (overwrite) Entries[i] = (key, Entries[i].Parts, srvs); return; }
            var idx = Entries.Count;
            var parts = preSplit ?? SplitTrim(key, ',');
            _idx[key] = idx;
            Entries.Add((key, parts, srvs));
            IndexEntry(idx, parts);
        }

        private void IndexEntry(int idx, string[] parts) {
            static void AddBucket(Dictionary<string, List<(int Idx, int Score)>> map, string k, int i, int sc) {
                if (!map.TryGetValue(k, out var list)) map[k] = list = [];
                list.Add((i, sc));
            }
            foreach (var raw in parts) {
                if (!IsExplicitPolicy(raw)) continue;
                switch (ClassifyDnsPattern(raw, out var key, out var sc)) {
                    case DnsPatternKind.ExactOrSuffix:
                        var s = key.ToString();
                        AddBucket(_exact, s, idx, sc);
                        AddBucket(_suffix, s, idx, sc);
                        break;
                    case DnsPatternKind.Suffix: AddBucket(_suffix, key.ToString(), idx, sc); break;
                    case DnsPatternKind.Exact: AddBucket(_exact, key.ToString(), idx, sc); break;
                    case DnsPatternKind.Wildcard: _wild.Add((raw, idx, sc)); break;
                }
            }
        }

        private void VisitMatches<TState>(
            string domain, ref TState state, EntryVisitor<TState> visit, WildcardFilter<TState>? shouldCheckWildcard = null) {
            var d = NormalizeDomainSpan(domain);
            if (d.IsEmpty) return;
            if (_exact.Count > 0 && _exact.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(d, out var ex))
                foreach (var (idx, sc) in ex) if (!visit(ref state, idx, sc)) return;
            if (_suffix.Count > 0) {
                var sl = _suffix.GetAlternateLookup<ReadOnlySpan<char>>();
                foreach (var suffix in new DomainSuffixEnumerator(d))
                    if (sl.TryGetValue(suffix, out var sf))
                        foreach (var (idx, sc) in sf) if (!visit(ref state, idx, sc)) return;
            }
            foreach (var (pat, idx, sc) in _wild)
                if ((shouldCheckWildcard == null || shouldCheckWildcard(in state, idx, sc))
                    && WildcardMatch(pat, domain) && !visit(ref state, idx, sc))
                    return;
        }

        public bool MatchesAnyDomain(string domain) {
            var matched = false;
            VisitMatches(domain, ref matched, static (ref bool m, int _, int _) => { m = true; return false; });
            return matched;
        }

        public (bool Matched, bool AllSelf) InspectBootstrap(string host, HashSet<string> selfSet) {
            var state = (Table: this, SelfSet: selfSet, Matched: false, HasNonSelf: false);
            VisitMatches(host, ref state, static (ref (PolicyTable Table, HashSet<string> SelfSet, bool Matched, bool HasNonSelf) st, int idx, int _) => {
                st.Matched = true;
                foreach (var s in st.Table.Entries[idx].Servers)
                    if (ParseDnsEndpoint(s).Host is { Length: > 0 } h && !st.SelfSet.Contains(h)) { st.HasNonSelf = true; return false; }
                return true;
            });
            return (state.Matched, state.Matched && !state.HasNonSelf);
        }

        public List<string>? FindBestMatch(string primary, string canonical) {
            var state = (BestSc: 0, BestIdx: int.MaxValue);
            static bool Better(in (int BestSc, int BestIdx) st, int idx, int sc) =>
                sc > st.BestSc || (sc == st.BestSc && idx < st.BestIdx);
            static bool Consider(ref (int BestSc, int BestIdx) st, int idx, int sc) {
                if (Better(in st, idx, sc)) st = (sc, idx);
                return true;
            }
            VisitMatches(primary, ref state, Consider, Better);
            if (!EqI(canonical, primary)) VisitMatches(canonical, ref state, Consider, Better);
            return state.BestSc > 0 ? Entries[state.BestIdx].Servers : null;
        }
    }

    private sealed class NodeDomainIndex {
        private readonly HashSet<string> _exact = new(CiCmp);
        private readonly HashSet<string> _properSuffixes = new(CiCmp);
        private readonly IReadOnlyList<string> _domains;

        public NodeDomainIndex(IReadOnlyList<string> domains) {
            _domains = domains;
            var sl = _properSuffixes.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var raw in domains) {
                var d = NormalizeDomainSpan(raw);
                if (d.IsEmpty) continue;
                var norm = d.Length == raw.Length ? raw : d.ToString();
                if (!_exact.Add(norm)) continue;
                foreach (var suffix in new DomainSuffixEnumerator(d))
                    if (!sl.Contains(suffix)) _properSuffixes.Add(suffix.ToString());
            }
        }

        public bool MatchesAnyPart(string[] parts) {
            if (_exact.Count == 0) return false;
            var el = _exact.GetAlternateLookup<ReadOnlySpan<char>>();
            var sl = _properSuffixes.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var raw in parts) {
                if (!IsExplicitPolicy(raw)) continue;
                switch (ClassifyDnsPattern(raw, out var key, out _)) {
                    case DnsPatternKind.ExactOrSuffix: if (el.Contains(key) || sl.Contains(key)) return true; break;
                    case DnsPatternKind.Suffix: if (sl.Contains(key)) return true; break;
                    case DnsPatternKind.Exact: if (el.Contains(key)) return true; break;
                    case DnsPatternKind.Wildcard: foreach (var d in _domains) if (WildcardMatch(raw, d)) return true; break;
                }
            }
            return false;
        }
    }

    private static (string Local, string Remote) ResolveDnsDefaults(AppSettings s) =>
        (NormDnsScheme(s.DnsLocal ?? "") ?? AC.DefaultDnsLocal, NormDnsScheme(s.DnsRemote ?? "") ?? AC.DefaultDnsRemote);

    private static (PolicyTable ProxyPol, PolicyTable MergedPol) BuildDnsSection(
        PooledBufferWriter<char>? sb, AppSettings s, bool ipv6, string fakeIpRange, bool hasGeoData, ProfileDnsConfig? profileDns,
        IReadOnlyDictionary<string, List<string>>? profileHosts, IReadOnlyList<ProxyNode> activeNodes,
        bool hasProxyProviders, RoutingContext routing, HostTable? preParsedHosts = null, Utf8JsonWriter? jsonWriter = null) {
        string[] baseDom = ["223.5.5.5", "119.29.29.29"], baseDir = ["223.5.5.5#DIRECT", "119.29.29.29#DIRECT"];
        var (local, remote) = ResolveDnsDefaults(s);
        var fastDom = DistinctTrim(EqI(local, AC.DefaultDnsLocal)
            ? [.. baseDom, AC.DefaultDnsLocal, "https://doh.pub/dns-query"] : [local, .. baseDom]);
        List<string> domTagged = [.. fastDom.Select(static r => SetDnsDetour(r, "DIRECT", false))];
        var detour = !EqI(s.ClashMode, "direct");
        var rawRem = DistinctTrim(EqI(remote, AC.DefaultDnsRemote) ? [AC.DefaultDnsRemote, "https://8.8.8.8/dns-query"] : [remote]);
        List<string> remRes = detour ? [.. rawRem.Select(static r => SetDnsDetour(r, WellKnownDomesticDnsHosts.Contains(
            ParseDnsEndpoint(r).Host) ? "DIRECT" : AC.GlobalGroup, false))] : rawRem;
        List<string> WithSys(List<string> tun, string[] b, bool hp) =>
            s.EnableTun ? tun : DistinctTrim(hp ? [.. b, "system"] : ["system", .. b]);
        var useProf = s.UseProfileDns && profileDns is { HasAnyEffectiveEntries: true };
        var listenPort = useProf && !string.IsNullOrWhiteSpace(profileDns!.Listen) ? ParseDnsEndpoint(profileDns.Listen).Port : null;
        bool UsableTok(string t) => (hasGeoData || !t.StartsWith("geosite:", Ci))
            && (!t.StartsWith("rule-set:", Ci) || routing.AvailableRuleProviders.Contains(t[9..].Trim()));
        List<string> SanList(IEnumerable<string>? raw) => !useProf || raw == null ? [] : DistinctTrim(raw.Select(x =>
            CleanToken(x, 1024) is { } e && NormDnsScheme(e) is { Length: > 0 } sch && !(s.EnableTun && EqI(sch, "system"))
            && !IsSelfDns(sch, listenPort) ? NormDnsFragment(sch, detour, routing.EffectiveOverrides, routing.AvailableTargets,
                routing.ForceProxy, routing.SourceTerm) : null));
        PolicyTable SanPol(IReadOnlyDictionary<string, List<string>>? raw, Func<IEnumerable<string>, List<string>>? tx = null) {
            PolicyTable dst = new();
            if (!useProf || raw == null) return dst;
            foreach (var (rk, rs) in raw)
                if (!string.IsNullOrWhiteSpace(rk) && SplitTrim(rk, ',').Where(t => UsableTok(t) && IsExplicitPolicy(t)).ToArray()
                    is { Length: > 0 } u && (tx != null ? tx(SanList(rs)) : SanList(rs)) is { Count: > 0 } srvs)
                    dst.Set(string.Join(',', u), srvs, preSplit: u);
            return dst;
        }
        var profDef = SanList(profileDns?.DefaultNameserver);
        var profFake = useProf && profileDns!.FakeIpFilter != null ? DistinctTrim(
            profileDns.FakeIpFilter.Select(static t => CleanToken(t, 512)).Where(t => t != null && UsableTok(t))) : [];
        var hosts = preParsedHosts ?? ParseHostTable(s.UseProfileDns ? profileHosts : null);
        var hasHosts = hosts.Ips.Count > 0 || hosts.Exact.Count > 0 || hosts.Wild.Count > 0;
        List<string> nodeDoms = [], aliasDoms = [], unmappedTgts = [], privNodeRes = [], privResHosts = [], privFilterDoms = [];
        HashSet<string> nodeSet = new(CiCmp), staticIpDoms = new(CiCmp), aliasSet = new(CiCmp), privHostSet = new(CiCmp), unmappedSet = new(CiCmp);
        Dictionary<string, HashSet<string>> selfGroups = new(CiCmp);
        void RecordChain(string seed, HashSet<string> set, List<string> list, bool stat, bool self = false, bool unm = false) {
            if (!hasHosts) {
                if (set.Add(seed)) list.Add(seed);
                if (self && !selfGroups.ContainsKey(seed)) selfGroups[seed] = new(CiCmp) { seed };
                if (unm && unmappedSet.Add(seed)) unmappedTgts.Add(seed);
                return;
            }
            var (canon, chain, ips) = TraceHostChain(seed, hosts);
            var grp = self ? new HashSet<string>(chain, CiCmp) : null;
            foreach (var d in chain) {
                if (set.Add(d)) list.Add(d);
                if (stat && ips != null) staticIpDoms.Add(d);
                if (grp != null) {
                    if (selfGroups.TryGetValue(d, out var ex)) ex.UnionWith(grp);
                    else selfGroups[d] = new(grp, CiCmp);
                }
            }
            if (unm && ips == null && unmappedSet.Add(canon)) unmappedTgts.Add(canon);
        }
        foreach (var seed in activeNodes.Where(static n => string.IsNullOrEmpty(n.CustomNodeId))
            .Select(static n => NormDomain(n.Server)).OfType<string>().Distinct(CiCmp))
            RecordChain(seed, nodeSet, nodeDoms, true);
        foreach (var seed in hosts.Exact.Values.Concat(hosts.Wild.Select(static a => a.Target)).Distinct(CiCmp))
            RecordChain(seed, aliasSet, aliasDoms, false, unm: true);

        PolicyTable psPol = new(), tmPol = new();
        if (useProf && !s.EnableDnsOverride) {
            static bool IsDirectPriv(string srv) => !IsPublicDns(srv) && !IsProxyDetouredDnsServer(srv);
            string NormTgt(string srv) => NormPolicySrv(srv, detour, s.ClashMode);
            void TrackHost(string srv) {
                if (NormDomain(ParseDnsEndpoint(srv).Host) is { } h) RecordChain(h, privHostSet, privResHosts, true, self: true);
            }
            var profProxy = SanList(profileDns!.ProxyServerNameserver);
            var privSrc = profProxy.Any(IsDirectPriv) ? profProxy
                : SanList(profileDns.Nameserver).Concat(SanList(profileDns.DirectNameserver)).Concat(profDef);
            privNodeRes = DistinctTrim(privSrc.Where(IsDirectPriv).Select(static r => SetDnsDetour(r, "DIRECT", true)));
            foreach (var srv in privNodeRes) TrackHost(srv);
            foreach (var (k, parts, srvs) in SanPol(profileDns.ProxyServerNameserverPolicy, PreferPrivateDns).Entries) {
                psPol.Set(k, srvs, preSplit: parts);
                tmPol.Set(k, srvs, preSplit: parts);
                privFilterDoms.AddRange(parts);
                foreach (var srv in srvs) TrackHost(srv);
            }
            var nsPolEntries = SanPol(profileDns.NameserverPolicy).Entries;
            var nodeDomIndex = nsPolEntries.Count > 0 ? new NodeDomainIndex(nodeDoms) : null;
            foreach (var (k, parts, srvs) in nsPolEntries) {
                var matchesNode = nodeDomIndex!.MatchesAnyPart(parts);
                if (srvs.Any(static srv => !IsPublicDns(srv))) privFilterDoms.AddRange(parts);
                if (matchesNode || srvs.Any(IsDirectPriv)) {
                    foreach (var srv in srvs) TrackHost(srv);
                    var dirSrvs = PreferPrivateDns(srvs);
                    psPol.Set(k, dirSrvs, false, parts);
                    tmPol.Set(k, matchesNode ? dirSrvs
                        : DistinctTrim(srvs.Where(static r => !IsPublicDns(r)).Select(NormTgt)), preSplit: parts);
                } else if (DistinctTrim(srvs.Select(NormTgt)) is { Count: > 0 } norm) {
                    tmPol.Set(k, norm, preSplit: parts);
                }
            }
            if (privHostSet.Count > 0) nodeDoms.RemoveAll(privHostSet.Contains);
            if (privNodeRes.Count > 0) {
                List<string> unm = [.. nodeDoms.Where(d => !staticIpDoms.Contains(d) && !psPol.MatchesAnyDomain(d))];
                AddChunked(psPol, unm, privNodeRes);
                AddChunked(tmPol, unm, privNodeRes);
                AddChunked(tmPol, [.. unmappedTgts.Where(d => !privHostSet.Contains(d) && !tmPol.MatchesAnyDomain(d))], privNodeRes, false);
            }
            if (privResHosts.Count > 0) {
                var boot = DistinctTrim(profDef.Where(IsPureIpDns).Select(static r => SetDnsDetour(r, "DIRECT", true))
                    .Concat(WithSys(domTagged, baseDir, privNodeRes.Count > 0 || privFilterDoms.Count > 0)));
                foreach (var ph in privResHosts) {
                    if (staticIpDoms.Contains(ph) || hosts.IpIndex.TryFindFirst(ph, out _)) continue;
                    var selfSet = selfGroups.TryGetValue(ph, out var g) ? g : new HashSet<string>(CiCmp) { ph };
                    if (tmPol.InspectBootstrap(ph, selfSet) is { Matched: false } or { AllSelf: true }) tmPol.Set(ph, boot, preSplit: [ph]);
                    if (psPol.InspectBootstrap(ph, selfSet).AllSelf) psPol.Set(ph, boot, preSplit: [ph]);
                }
            }
        }
        if (sb == null && jsonWriter == null) return (psPol, tmPol);

        var isFakeIp = s.EnableTun && AC.NormalizeTunDnsMode(s.TunDnsMode) == "fake-ip";
        List<string>? fakeIpFilter = null;
        if (isFakeIp) {
            var extra = profFake.Concat(s.UseProfileDns && profileHosts is { Count: > 0 }
                ? profileHosts.Keys.Select(static k => CleanToken(k)).OfType<string>() : []).Concat(aliasDoms);
            if (s.TunBypassDomains.Count > 0)
                extra = extra.Concat(ModelNormalizers.NormalizeTunBypassDomains(s.TunBypassDomains).Select(ToFakeIpFilterToken));
            extra = extra.Concat(nodeDoms);
            if (!s.EnableDnsOverride) extra = extra.Concat(privFilterDoms).Concat(privResHosts);
            fakeIpFilter = DistinctTrim(extra.Concat(
                hasGeoData ? [.. BaseFakeIpFilters, "geosite:private", "geosite:cn"] : BaseFakeIpFilters));
        }

        List<string>? localPol = null, defaultNs = null, proxyServerNs = null, directNs = null;
        string[]? fallbackCidrs = null;
        if (!s.EnableDnsOverride) {
            var hasPriv = privNodeRes.Count > 0 || privFilterDoms.Count > 0;
            localPol = WithSys(domTagged, baseDir, hasPriv);
            HashSet<string> remNodes = new(nodeDoms, CiCmp);
            List<string> customDoms = [.. activeNodes.Where(static n => !string.IsNullOrEmpty(n.CustomNodeId))
                .Select(static n => NormDomain(n.Server)).OfType<string>()
                .Where(d => !remNodes.Contains(d) && !staticIpDoms.Contains(d) && !privHostSet.Contains(d)).Distinct(CiCmp)];
            defaultNs = DistinctTrim(profDef.Where(IsPureIpDns).Concat(baseDom));
            var privPs = hasProxyProviders && privNodeRes.Count > 0;
            proxyServerNs = privPs ? privNodeRes : fastDom;
            if (privPs && customDoms.Count > 0) AddChunked(psPol, customDoms, domTagged, false);
            directNs = WithSys(fastDom, baseDom, hasPriv);
            if (hasGeoData) {
                tmPol.Set("geosite:cn,private", localPol, false);
                tmPol.Set("geosite:gfw,geolocation-!cn", remRes, false);
            }
            fallbackCidrs = ["240.0.0.0/4", "0.0.0.0/32"];
        }

        if (jsonWriter != null) {
            static void WriteJsonSeq(Utf8JsonWriter jw, string key, IEnumerable<string> items) {
                jw.WriteStartArray(key);
                foreach (var x in items) jw.WriteStringValue(x);
                jw.WriteEndArray();
            }
            static void WriteJsonSeqMap(Utf8JsonWriter jw, string key, PolicyTable t) {
                if (t.Entries.Count == 0) return;
                jw.WriteStartObject(key);
                foreach (var (ek, _, v) in t.Entries) WriteJsonSeq(jw, ek, v);
                jw.WriteEndObject();
            }

            jsonWriter.WriteStartObject();
            jsonWriter.WriteBoolean("enable", true);
            jsonWriter.WriteBoolean("ipv6", ipv6);
            jsonWriter.WriteBoolean("use-hosts", true);
            jsonWriter.WriteBoolean("use-system-hosts", true);
            jsonWriter.WriteBoolean("respect-rules", true);
            if (!s.EnableDnsOverride) jsonWriter.WriteBoolean("direct-nameserver-follow-policy", true);
            if (isFakeIp) {
                jsonWriter.WriteString("enhanced-mode", "fake-ip");
                if (!string.IsNullOrEmpty(fakeIpRange)) jsonWriter.WriteString("fake-ip-range", fakeIpRange);
                if (ipv6) jsonWriter.WriteString("fake-ip-range6", "fc00::/18");
                WriteJsonSeq(jsonWriter, "fake-ip-filter", fakeIpFilter!);
            } else {
                jsonWriter.WriteString("enhanced-mode", "redir-host");
            }
            if (s.EnableDnsOverride) {
                WriteJsonSeq(jsonWriter, "default-nameserver", baseDom);
                WriteJsonSeq(jsonWriter, "proxy-server-nameserver", fastDom);
                WriteJsonSeq(jsonWriter, "direct-nameserver", fastDom);
                if (hasGeoData) {
                    jsonWriter.WriteStartObject("nameserver-policy");
                    WriteJsonSeq(jsonWriter, "geosite:cn,private", domTagged);
                    jsonWriter.WriteEndObject();
                }
                WriteJsonSeq(jsonWriter, "nameserver", remRes);
            } else {
                WriteJsonSeq(jsonWriter, "default-nameserver", defaultNs!);
                WriteJsonSeq(jsonWriter, "proxy-server-nameserver", proxyServerNs!);
                WriteJsonSeqMap(jsonWriter, "proxy-server-nameserver-policy", psPol);
                WriteJsonSeq(jsonWriter, "direct-nameserver", directNs!);
                WriteJsonSeqMap(jsonWriter, "nameserver-policy", tmPol);
                WriteJsonSeq(jsonWriter, "nameserver", localPol!);
                WriteJsonSeq(jsonWriter, "fallback", remRes);
                jsonWriter.WriteStartObject("fallback-filter");
                jsonWriter.WriteBoolean("geoip", hasGeoData);
                if (hasGeoData) jsonWriter.WriteString("geoip-code", "CN");
                WriteJsonSeq(jsonWriter, "ipcidr", fallbackCidrs!);
                jsonWriter.WriteEndObject();
            }
            jsonWriter.WriteEndObject();
            return (psPol, tmPol);
        }

        var dw = new YamlWriter(sb!).Sub("dns");
        dw.Raw($"  enable: true\n  ipv6: {(ipv6 ? "true" : "false")}\n" +
               "  use-hosts: true\n  use-system-hosts: true\n  respect-rules: true\n");
        if (!s.EnableDnsOverride) dw.Prop("direct-nameserver-follow-policy", true);
        if (isFakeIp) {
            dw.Opts(("enhanced-mode", "fake-ip"), ("fake-ip-range", fakeIpRange), ("fake-ip-range6", ipv6 ? "fc00::/18" : null));
            dw.Seq("fake-ip-filter", fakeIpFilter!);
        } else {
            dw.Prop("enhanced-mode", "redir-host");
        }
        if (s.EnableDnsOverride) {
            dw.Seq("default-nameserver", baseDom);
            dw.Seq("proxy-server-nameserver", fastDom);
            dw.Seq("direct-nameserver", fastDom);
            if (hasGeoData) dw.Sub("nameserver-policy").Seq("geosite:cn,private", domTagged);
            dw.Seq("nameserver", remRes);
            return (psPol, tmPol);
        }
        dw.Seq("default-nameserver", defaultNs!);
        dw.Seq("proxy-server-nameserver", proxyServerNs!);
        dw.SeqMap("proxy-server-nameserver-policy", psPol);
        dw.Seq("direct-nameserver", directNs!);
        dw.SeqMap("nameserver-policy", tmPol);
        dw.Seq("nameserver", localPol!);
        dw.Seq("fallback", remRes);
        var ff = dw.Sub("fallback-filter");
        ff.Prop("geoip", hasGeoData);
        if (hasGeoData) ff.Prop("geoip-code", "CN");
        ff.Seq("ipcidr", fallbackCidrs!);
        return (psPol, tmPol);
    }

    private sealed class EffectiveDnsCacheKey(
        HydratedSubscription? profile, bool useProfileDns, bool enableDnsOverride, bool enableTun, bool useBuiltinRules,
        string clashMode, string dnsLocal, string dnsRemote, string mainConfigYaml, string ruleOverridesKey) : IEquatable<EffectiveDnsCacheKey> {
        private readonly WeakReference<HydratedSubscription>? _profileRef = profile != null ? new(profile) : null;
        private readonly int _profileHash = RuntimeHelpers.GetHashCode(profile);
        private readonly long _profileRev = profile?.ContentRevision ?? 0;
        private readonly string _profileCfgHash = profile?.ConfigHash ?? "";
        public bool UseProfileDns { get; } = useProfileDns;
        public bool EnableDnsOverride { get; } = enableDnsOverride;
        public bool EnableTun { get; } = enableTun;
        public bool UseBuiltinRules { get; } = useBuiltinRules;
        public string ClashMode { get; } = clashMode;
        public string DnsLocal { get; } = dnsLocal;
        public string DnsRemote { get; } = dnsRemote;
        public string MainConfigYaml { get; } = mainConfigYaml;
        public string RuleOverridesKey { get; } = ruleOverridesKey;
        public bool IsDead => _profileRef != null && !_profileRef.TryGetTarget(out _);

        public bool Equals(EffectiveDnsCacheKey? other) =>
            other != null
            && ((_profileRef == null && other._profileRef == null)
                || (_profileRef != null && other._profileRef != null
                    && _profileHash == other._profileHash
                    && _profileRev == other._profileRev
                    && Eq(_profileCfgHash, other._profileCfgHash)
                    && _profileRef.TryGetTarget(out var p1)
                    && other._profileRef.TryGetTarget(out var p2)
                    && ReferenceEquals(p1, p2)))
            && UseProfileDns == other.UseProfileDns
            && EnableDnsOverride == other.EnableDnsOverride
            && EnableTun == other.EnableTun
            && UseBuiltinRules == other.UseBuiltinRules
            && Eq(ClashMode, other.ClashMode)
            && Eq(DnsLocal, other.DnsLocal)
            && Eq(DnsRemote, other.DnsRemote)
            && Eq(MainConfigYaml, other.MainConfigYaml)
            && Eq(RuleOverridesKey, other.RuleOverridesKey);

        public override bool Equals(object? obj) => obj is EffectiveDnsCacheKey other && Equals(other);
        public override int GetHashCode() {
            HashCode hc = new();
            hc.Add(_profileHash);
            hc.Add(_profileRev);
            hc.Add(_profileCfgHash, OrdCmp);
            hc.Add(UseProfileDns);
            hc.Add(EnableDnsOverride);
            hc.Add(EnableTun);
            hc.Add(UseBuiltinRules);
            hc.Add(ClashMode, OrdCmp);
            hc.Add(DnsLocal, OrdCmp);
            hc.Add(DnsRemote, OrdCmp);
            hc.Add(MainConfigYaml, OrdCmp);
            hc.Add(RuleOverridesKey, OrdCmp);
            return hc.ToHashCode();
        }
    }

    private sealed record EffectiveDnsSnapshot(
        MainConfigOverlay? MainOverlay, HostTable Hosts, PolicyTable? ProxyPol, PolicyTable? MergedPol,
        List<string>? CustomDnsDirect, List<string>? CustomDnsFallback);

    private const int EffectiveDnsCacheCapacity = 4;
    private static readonly Lock EffectiveDnsCacheLock = new();
    private static readonly List<(EffectiveDnsCacheKey Key, EffectiveDnsSnapshot Snapshot)> EffectiveDnsCache = new(EffectiveDnsCacheCapacity);
    private static long _effectiveDnsCacheBuildCount;
    internal static long EffectiveDnsCacheBuildCount => Volatile.Read(ref _effectiveDnsCacheBuildCount);

    private static string BuildRuleOverridesCacheKey(Dictionary<string, string>? overrides) {
        if (overrides is not { Count: > 0 }) return "";
        var pairs = new (string K, string V)[overrides.Count];
        var idx = 0;
        foreach (var (k, v) in overrides) pairs[idx++] = (k, v ?? "");
        Array.Sort(pairs, static (a, b) => string.CompareOrdinal(a.K, b.K));
        return string.Join('\0', pairs.Select(static p => $"{p.K}={p.V}"));
    }

    private static EffectiveDnsSnapshot GetOrBuildEffectiveDnsSnapshot(HydratedSubscription? profile, AppSettings s) {
        var key = new EffectiveDnsCacheKey(
            profile, s.UseProfileDns, s.EnableDnsOverride, s.EnableTun, s.UseBuiltinRules,
            s.ClashMode ?? "", s.DnsLocal ?? "", s.DnsRemote ?? "",
            string.IsNullOrWhiteSpace(s.MainConfigYaml) ? "" : s.MainConfigYaml,
            BuildRuleOverridesCacheKey(s.RuleOverrides));
        lock (EffectiveDnsCacheLock) {
            for (var i = EffectiveDnsCache.Count - 1; i >= 0; i--)
                if (EffectiveDnsCache[i].Key.IsDead) EffectiveDnsCache.RemoveAt(i);
            for (var i = 0; i < EffectiveDnsCache.Count; i++) {
                if (!EffectiveDnsCache[i].Key.Equals(key)) continue;
                var hit = EffectiveDnsCache[i];
                if (i > 0) {
                    EffectiveDnsCache.RemoveAt(i);
                    EffectiveDnsCache.Insert(0, hit);
                }
                return hit.Snapshot;
            }
        }

        Interlocked.Increment(ref _effectiveDnsCacheBuildCount);
        var mainOverlay = string.IsNullOrWhiteSpace(s.MainConfigYaml) ? null : TryParseMainConfigOverlay(s.MainConfigYaml);
        var effectiveHosts = MergeMainConfigHosts(s.UseProfileDns ? profile?.ClashHosts : null, mainOverlay?.Hosts);
        var hosts = ParseHostTable(effectiveHosts);
        List<string>? customDirect = null, customFallback = null;
        PolicyTable? psPol = null, tmPol = null;
        if (mainOverlay?.Dns is { ValueKind: JK.Object } customDns) {
            Dictionary<string, JsonElement> dm = new(CiCmp);
            foreach (var (dk, dv) in DedupeJsonProps(customDns)) dm[dk.Trim()] = dv;
            List<string> ReadDns(string k) =>
                !TryGetNonNull(dm, k, out var el) ? []
                : el.ValueKind == JK.Array ? ExtractNonEmptyStringList(el)
                : el.ValueKind == JK.String && CleanToken(el.GetString(), 1024) is { } sv ? [sv] : [];
            var ns = ReadDns("nameserver");
            customDirect = ReadDns("direct-nameserver") is { Count: > 0 } ds ? ds : ns;
            customFallback = ReadDns("fallback") is { Count: > 0 } fs ? fs : ns;
        } else if (profile != null && s.UseProfileDns && !s.EnableDnsOverride && profile.ClashDns is { HasAnyEffectiveEntries: true }) {
            List<string> pNames = [.. profile.Nodes.Where(static n => n != null && IsNodeSupported(n, out _)).Select(static n => n.Name)];
            List<string> prNames = [.. ProxyProviderValidator.NormalizeProxyProviders(profile.ClashProxyProviders).Keys];
            (psPol, tmPol) = BuildDnsSection(null, s, false, "", true, profile.ClashDns, effectiveHosts, profile.Nodes, false,
                PrepareRoutingContext(profile, s, pNames, prNames), hosts);
        }
        var snapshot = new EffectiveDnsSnapshot(mainOverlay, hosts, psPol, tmPol, customDirect, customFallback);

        lock (EffectiveDnsCacheLock) {
            for (var i = EffectiveDnsCache.Count - 1; i >= 0; i--)
                if (EffectiveDnsCache[i].Key.IsDead || EffectiveDnsCache[i].Key.Equals(key))
                    EffectiveDnsCache.RemoveAt(i);
            if (EffectiveDnsCache.Count >= EffectiveDnsCacheCapacity) EffectiveDnsCache.RemoveAt(EffectiveDnsCache.Count - 1);
            EffectiveDnsCache.Insert(0, (key, snapshot));
        }
        return snapshot;
    }

    internal static (string Resolver, string Detour, string? ProfilePrivateServer) DescribeEffectiveDnsForHost(
        HydratedSubscription? profile, AppSettings s, string host, string finalOutbound) {
        var (local, remote) = ResolveDnsDefaults(s);
        var def = (finalOutbound == "DIRECT" ? (s.EnableTun || s.EnableDnsOverride ? local : $"system, {local}") : remote,
            finalOutbound != "DIRECT" ? AC.ProxyGroup : "DIRECT", (string?)null);
        if (NormDomain(host) is not { } normHost) return def;
        var snap = GetOrBuildEffectiveDnsSnapshot(profile, s);
        var (canon, _, staticIps) = TraceHostChain(normHost, snap.Hosts);
        if (staticIps is { Count: > 0 }) return ($"hosts ({string.Join(", ", staticIps)})", "HOSTS", null);
        if (snap.MainOverlay?.Dns is { ValueKind: JK.Object }) {
            var srvs = finalOutbound == "DIRECT" ? snap.CustomDnsDirect : snap.CustomDnsFallback;
            return srvs is { Count: > 0 }
                ? (srvs.Count > 1 ? $"{srvs[0]} (+{srvs.Count - 1})" : srvs[0], GetDnsDetourToken(srvs[0]) ?? def.Item2, null)
                : def;
        }
        if (snap.ProxyPol == null || snap.MergedPol == null) return def;
        return (snap.ProxyPol.FindBestMatch(normHost, canon) ?? snap.MergedPol.FindBestMatch(normHost, canon)) is { Count: > 0 } m
            ? (m.Count > 1 ? $"{m[0]} (+{m.Count - 1})" : m[0], GetDnsDetourToken(m[0]) ?? def.Item2, m[0]) : def;
    }

    // --- DNS Policy & Host Helpers ---
    private sealed class HostPatternIndex<TValue> {
        private readonly Dictionary<string, (int Order, TValue Value)> _exact = new(CiCmp);
        private readonly Dictionary<string, (int Order, TValue Value)> _suffix = new(CiCmp);
        private readonly List<(int Order, string Pattern, TValue Value)> _general = [];

        public void Add(string pattern, int order, TValue value) {
            switch (ClassifyDnsPattern(pattern, out var key, out _)) {
                case DnsPatternKind.ExactOrSuffix:
                    var s = key.ToString();
                    _exact.TryAdd(s, (order, value));
                    _suffix.TryAdd(s, (order, value));
                    break;
                case DnsPatternKind.Suffix: _suffix.TryAdd(key.ToString(), (order, value)); break;
                case DnsPatternKind.Exact: _exact.TryAdd(key.ToString(), (order, value)); break;
                case DnsPatternKind.Wildcard: _general.Add((order, pattern, value)); break;
            }
        }

        public bool TryFindFirst(string domain, out TValue value) {
            var d = NormalizeDomainSpan(domain);
            if (d.IsEmpty) { value = default!; return false; }
            var bestOrder = int.MaxValue;
            TValue bestVal = default!;
            if (_exact.Count > 0 && _exact.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(d, out var ex) && ex.Order < bestOrder)
                (bestOrder, bestVal) = ex;
            if (_suffix.Count > 0) {
                var sl = _suffix.GetAlternateLookup<ReadOnlySpan<char>>();
                foreach (var suffix in new DomainSuffixEnumerator(d))
                    if (sl.TryGetValue(suffix, out var sf) && sf.Order < bestOrder)
                        (bestOrder, bestVal) = sf;
            }
            foreach (var (ord, pat, val) in _general) {
                if (ord >= bestOrder) break;
                if (WildcardMatch(pat, domain)) { (bestOrder, bestVal) = (ord, val); break; }
            }
            if (bestOrder != int.MaxValue) { value = bestVal; return true; }
            value = default!;
            return false;
        }
    }

    private sealed record HostTable(
        List<(string Pattern, List<string> Ips)> Ips, Dictionary<string, string> Exact, List<(string Pattern, string Target)> Wild,
        HostPatternIndex<List<string>> IpIndex, HostPatternIndex<string> WildIndex);
    private static string? CleanToken(string? raw, int max = int.MaxValue) =>
        !string.IsNullOrWhiteSpace(raw) && raw.Trim() is var t && t.Length <= max && t.IndexOfAny(['\r', '\n']) < 0 ? t : null;
    private static string[] SplitTrim(string s, char sep) => s.Split(sep, TrimSplit);
    private static void AddChunked(PolicyTable t, IReadOnlyList<string> doms, List<string> srvs, bool overwrite = true) {
        foreach (var ch in doms.Chunk(16)) t.Set(string.Join(',', ch), srvs, overwrite, ch);
    }
    private static string? NormDomain(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) && raw.Trim().TrimEnd('.').ToLowerInvariant() is { Length: > 0 and <= 253 } s
        && s.IndexOfAny([' ', '\t', '\r', '\n', '/', ':']) < 0 && !IPAddress.TryParse(s.Trim('[', ']'), out _) ? s : null;
    private static bool IsSysOrDhcp(string s) => EqI(s, "system") || s.StartsWith("dhcp://", Ci);
    private static (string BasePart, string? Fragment) SplitDnsFrag(string entry) =>
        entry.Trim() is var t && t.IndexOf('#') is >= 0 and var i ? (t[..i].Trim(), t[(i + 1)..].Trim()) : (t, null);
    private static bool IsPureIpDns(string s) => ParseDnsEndpoint(s).Host is { Length: > 0 } h && IPAddress.TryParse(h, out _);
    private static bool IsPublicDns(string s) => ParseDnsEndpoint(s).Host is var h
        && (h.Length == 0 || IsSysOrDhcp(h) || WellKnownDomesticDnsHosts.Contains(h) || WellKnownForeignPublicDnsHosts.Contains(h));
    private static string? GetDnsDetourToken(string s) => SplitDnsFrag(s).Fragment is { Length: > 0 } f
        && SplitTrim(f, '&').FirstOrDefault() is { Length: > 0 } t && !t.Contains('=') ? t : null;
    internal static bool IsProxyDetouredDnsServer(string server) => GetDnsDetourToken(server) is { } d && !EqI(d, "DIRECT");
    private static bool IsExplicitPolicy(ReadOnlySpan<char> part) {
        var p = part.Trim();
        return !p.IsEmpty && !p.StartsWith("geosite:", Ci) && !p.StartsWith("rule-set:", Ci)
            && !p.SequenceEqual("*") && !p.SequenceEqual("+*") && !p.SequenceEqual(".*") && !p.SequenceEqual("+.*");
    }
    private static List<string> PreferPrivateDns(IEnumerable<string> srvs) =>
        DistinctTrim(srvs.Select(static s => SetDnsDetour(s, "DIRECT", true))) is var all
        && all.Where(static s => !IsPublicDns(s)).ToList() is { Count: > 0 } priv ? priv : all;
    private static List<string> DistinctTrim(IEnumerable<string?> items) =>
        [.. items.Where(static r => !string.IsNullOrWhiteSpace(r)).Select(static r => r!.Trim()).Distinct(CiCmp)];
    private static bool IsSelfDns(string srv, int? listenPort) => ParseDnsEndpoint(srv) is var (h, port)
        && (h.StartsWith("198.18.", Ord) || h.StartsWith("198.19.", Ord) || h.StartsWith("100.127.", Ord)
            || ((EqI(h, "localhost") || Eq(h, "::1") || h.StartsWith("127.", Ord))
                && (port is null or 53 || (listenPort.HasValue && port.Value == listenPort.Value))));

    private static HostTable ParseHostTable(IReadOnlyDictionary<string, List<string>>? profileHosts) {
        List<(string, List<string>)> ips = [];
        Dictionary<string, string> exact = new(CiCmp);
        List<(string, string)> wild = [];
        HostPatternIndex<List<string>> ipIndex = new();
        HostPatternIndex<string> wildIndex = new();
        if (profileHosts is not { Count: > 0 }) return new(ips, exact, wild, ipIndex, wildIndex);
        foreach (var (rk, rv) in profileHosts) {
            if (CleanToken(rk)?.TrimEnd('.').ToLowerInvariant() is not { Length: > 0 } k || rv is not { Count: > 0 }) continue;
            List<string> parsed = [.. rv.Select(static v => v?.Trim().Trim('[', ']'))
                .Where(static v => !string.IsNullOrEmpty(v) && IPAddress.TryParse(v, out _)).OfType<string>().Distinct(CiCmp)];
            if (parsed.Count > 0) {
                ipIndex.Add(k, ips.Count, parsed);
                ips.Add((k, parsed));
            } else if (rv.Select(NormDomain).FirstOrDefault(static t => t != null) is { } tgt && !EqI(tgt, k)) {
                if (k.Contains('*') || k.StartsWith("+.", Ord) || k[0] == '.') {
                    wildIndex.Add(k, wild.Count, tgt);
                    wild.Add((k, tgt));
                } else {
                    exact.TryAdd(k, tgt);
                }
            }
        }
        return new(ips, exact, wild, ipIndex, wildIndex);
    }

    private static (string Canonical, List<string> Chain, List<string>? StaticIps) TraceHostChain(string seed, HostTable h) {
        var cur = seed;
        List<string> chain = [];
        HashSet<string> visited = new(CiCmp);
        for (var hop = 0; hop < 6 && visited.Add(cur); hop++) {
            chain.Add(cur);
            if (h.IpIndex.TryFindFirst(cur, out var ips)) return (cur, chain, ips);
            var next = h.Exact.TryGetValue(cur, out var ex) ? ex : h.WildIndex.TryFindFirst(cur, out var w) ? w : null;
            if (string.IsNullOrEmpty(next) || EqI(next, cur)) break;
            cur = next;
        }
        return (cur, chain, null);
    }

    private static (string Host, int? Port) ParseDnsEndpoint(string server) {
        if (string.IsNullOrWhiteSpace(server)) return ("", null);
        var (bp, _) = SplitDnsFrag(server);
        if (IsSysOrDhcp(bp)) return (bp.ToLowerInvariant(), null);
        static int? Port(ReadOnlySpan<char> s) => int.TryParse(s, NumberStyles.None, Inv, out var p) ? p : null;
        string host = bp;
        int? port = null;
        if (bp.Contains("://", Ord)) {
            if (Uri.TryCreate(bp, UriKind.Absolute, out var u)) (host, port) = (u.Host, u.Port > 0 ? u.Port : null);
        } else if (bp.StartsWith('[') && bp.IndexOf(']') is > 1 and var cl) {
            host = bp[1..cl];
            if (cl + 2 < bp.Length && bp[cl + 1] == ':') port = Port(bp.AsSpan(cl + 2));
        } else if (bp.AsSpan().Count(':') == 1 && bp.IndexOf(':') is var c) {
            host = bp[..c];
            port = Port(bp.AsSpan(c + 1));
        }
        return (host.Trim().Trim('[', ']').TrimEnd('.').ToLowerInvariant(), port);
    }

    private static bool IsPrivateOrLoopbackIp(string host) {
        if (!IPAddress.TryParse(host, out var ip)) return false;
        if (IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        return ip.AddressFamily == AddressFamily.InterNetwork ? b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127)
            : ip.AddressFamily == AddressFamily.InterNetworkV6 && ((b[0] & 0xFE) == 0xFC || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80));
    }

    private static string SetDnsDetour(string srv, string detour, bool force) {
        if (string.IsNullOrWhiteSpace(srv)) return srv;
        var (bp, frag) = SplitDnsFrag(srv);
        if (IsSysOrDhcp(bp)) return force ? srv.Trim() : srv;
        if (!force && GetDnsDetourToken(srv) != null) return srv;
        var fmt = !bp.Contains("://", Ord) && !bp.StartsWith('[') && bp.AsSpan().Count(':') > 1 ? $"[{bp}]" : bp;
        var tail = string.IsNullOrEmpty(frag) ? null
            : force ? string.Join('&', SplitTrim(frag, '&').Where(static p => p.Contains('='))) : frag;
        return string.IsNullOrEmpty(tail) ? $"{fmt}#{detour}" : $"{fmt}#{detour}&{tail}";
    }

    private static string NormPolicySrv(string srv, bool detour, string clashMode) {
        if (string.IsNullOrWhiteSpace(srv)) return srv;
        var (bp, _) = SplitDnsFrag(srv);
        if (GetDnsDetourToken(srv) != null || IsSysOrDhcp(bp)) return srv;
        var host = ParseDnsEndpoint(bp).Host;
        return WellKnownForeignPublicDnsHosts.Contains(host) ? (detour ? SetDnsDetour(srv, AC.GlobalGroup, false) : srv)
            : IsPrivateOrLoopbackIp(host) && !EqI(clashMode, "global") ? srv : SetDnsDetour(srv, "DIRECT", false);
    }

    private static string? NormDnsScheme(string entry) {
        var (bp, frag) = SplitDnsFrag(entry);
        if (string.IsNullOrEmpty(bp)) return null;
        if (EqI(bp, "system")) bp = "system";
        else if (bp.IndexOf("://", Ord) is > 0 and var sep) {
            var (sch, rest) = (bp[..sep].ToLowerInvariant(), bp[(sep + 3)..]);
            bp = string.IsNullOrWhiteSpace(rest) ? null : sch is "h3" or "http3" or "https" ? $"https://{rest}"
                : sch is "tls" or "tcp" or "udp" or "dhcp" ? $"{sch}://{rest}" : null;
            if (bp == null) return null;
        }
        return frag != null ? $"{bp}#{frag}" : bp;
    }

    private static int MatchSpecificity(string[] parts, string domain) {
        var best = 0;
        foreach (var raw in parts) {
            if (!IsExplicitPolicy(raw) || !WildcardMatch(raw, domain)) continue;
            var p = raw.AsSpan().Trim().TrimEnd('.');
            var exact = !p.StartsWith("+.") && !p.StartsWith("*.") && p[0] != '.' && !p.Contains('*');
            best = Math.Max(best, exact ? 10_000 + p.Length : 1_000 + p.TrimStart(".*+").Length);
        }
        return best;
    }

    internal static bool WildcardMatch(string pattern, string domain) {
        static bool EndsDot(ReadOnlySpan<char> d, ReadOnlySpan<char> s) =>
            d.Length > s.Length && d.EndsWith(s, Ci) && d[d.Length - s.Length - 1] == '.';
        ReadOnlySpan<char> p = pattern.AsSpan().Trim().TrimEnd('.'), d = domain.AsSpan().Trim().TrimEnd('.');
        if (p.IsEmpty || d.IsEmpty) return false;
        if (p.Equals(d, Ci)) return true;
        if (p.StartsWith("+.") || p.StartsWith("*.")) return (p[0] == '+' && d.Equals(p[2..], Ci)) || EndsDot(d, p[2..]);
        if (p[0] == '.') return EndsDot(d, p[1..]);
        if (!p.Contains('*')) return false;
        int pi = 0, di = 0, star = -1, match = 0;
        while (di < d.Length) {
            if (pi < p.Length && char.ToUpperInvariant(p[pi]) == char.ToUpperInvariant(d[di])) { pi++; di++; } else if (pi < p.Length && p[pi] == '*') (star, match) = (pi++, di);
            else if (star >= 0 && d[match] != '.') (pi, di) = (star + 1, ++match);
            else return false;
        }
        while (pi < p.Length && p[pi] == '*') pi++;
        return pi == p.Length;
    }

    private static string NormDnsFragment(
        string entry, bool detour, Dictionary<string, string> ov, HashSet<string> tgts,
        bool forceProxy = false, Dictionary<string, string>? sourceTerm = null) {
        var (bp, frag) = SplitDnsFrag(entry);
        if (frag == null) return entry;
        if (string.IsNullOrEmpty(bp)) return "";
        var parts = SplitTrim(frag, '&');
        if (parts.Length == 0) return bp;
        if (parts[0].Contains('=')) return $"{bp}#{string.Join('&', parts)}";
        var mapped = MapRuleTargetSpan(parts[0].AsSpan(), ov, tgts, forceProxy, sourceTerm);
        if (mapped == AC.ProxyGroup) mapped = detour ? AC.GlobalGroup : "DIRECT";
        var keep = mapped is "DIRECT" or "REJECT" or AC.GlobalGroup
            || (tgts.Contains(mapped) && mapped.All(static c => c > 0x20 && c < 0x7F));
        var rest = parts.Length > 1 ? string.Join('&', parts[1..]) : null;
        return keep ? (rest != null ? $"{bp}#{mapped}&{rest}" : $"{bp}#{mapped}") : (rest != null ? $"{bp}#{rest}" : bp);
    }

    // --- Fallback, Regex, Rules & Name Allocation ---
    public static List<string> ResolveCustomFallbackNames(HydratedSubscription? profile) =>
        profile == null ? [] : ResolveCustomFallbackNames(profile.FallbackNodes, profile.Nodes);

    public static List<string> ResolveCustomFallbackNames(
        IReadOnlyList<FallbackNodeEntry>? configured, IReadOnlyList<ProxyNode>? nodes) =>
        configured is not { Count: > 0 } || nodes is not { Count: > 0 } ? [] : ResolveCustomFallbackMembers(configured,
            [.. nodes.Where(static n => n != null && !string.IsNullOrWhiteSpace(n.Name) && IsNodeSupported(n, out _))
                .Select(static n => (n, n.Name))]);

    internal static List<string> ResolveCustomFallbackMembers(
        IReadOnlyList<FallbackNodeEntry>? configured, IReadOnlyList<(ProxyNode Node, string EffectiveName)> entries) {
        if (configured is not { Count: > 0 } || entries.Count == 0) return [];
        Dictionary<string, string> byName = new(entries.Count * 2, OrdCmp);
        foreach (var (_, eff) in entries) if (!string.IsNullOrWhiteSpace(eff)) byName.TryAdd(eff, eff);
        foreach (var (node, eff) in entries) if (!string.IsNullOrWhiteSpace(node.Name)) byName.TryAdd(node.Name, eff);
        Dictionary<string, string>? byFp = null;
        List<string> res = new(configured.Count);
        HashSet<string> seen = new(OrdCmp);
        foreach (var e in configured.Where(static x => x != null && !string.IsNullOrWhiteSpace(x.Name))) {
            if (!byName.TryGetValue(e.Name, out var m) && !string.IsNullOrWhiteSpace(e.Fingerprint))
                (byFp ??= entries.Select(static x => (Fp: Dart.Core.Serialization.ModelFingerprints.NodeFingerprint(x.Node), x.EffectiveName))
                    .Where(static x => !string.IsNullOrEmpty(x.Fp)).GroupBy(static x => x.Fp, OrdCmp)
                    .ToDictionary(static g => g.Key, static g => g.First().EffectiveName, OrdCmp)).TryGetValue(e.Fingerprint, out m);
            if (!string.IsNullOrEmpty(m) && seen.Add(m)) res.Add(m);
        }
        return res;
    }

    private static bool HasUnsupportedRustRegexSyntax(string? p) {
        if (string.IsNullOrEmpty(p)) return false;
        if (p.Contains("(?=", Ord) || p.Contains("(?!", Ord) || p.Contains("(?<=", Ord) || p.Contains("(?<!", Ord)) return true;
        for (var i = 0; i < p.Length - 1; i++) {
            if (p[i] != '\\') continue;
            if (p[i + 1] == '\\') i++;
            else if (p[i + 1] is >= '1' and <= '9') return true;
        }
        return false;
    }

    private static (List<string> Rules, bool HasProcessRules) AssembleRules(
        AppSettings s, bool hasGeoData, IReadOnlyList<string> extraRules, IReadOnlyList<string> clashRules,
        Dictionary<string, string> overrides, HashSet<string> ruleProviders, HashSet<string> targets,
        bool forceProxy = false, Dictionary<string, string>? sourceTerm = null,
        IReadOnlyList<string>? mainPrependRules = null, IReadOnlyList<string>? mainAppendRules = null) {
        if (s.ClashMode == "block") return (["MATCH,REJECT"], false);
        var baseLan = !s.EnableTun || s.TunBypassLan ? AC.PrivateLanRules : AC.LoopbackAndLinkLocalRules;
        var extraCap = (mainPrependRules?.Count ?? 0) + (mainAppendRules?.Count ?? 0);
        var rules = new List<string>(baseLan.Length + extraRules.Count + clashRules.Count + extraCap + 16);
        rules.AddRange(baseLan);
        var hasProc = false;
        if (s.EnableTun) {
            foreach (var cidr in ModelNormalizers.NormalizeTunBypassCidrs(s.TunBypassCidrs))
                if ($"{(cidr.Contains(':') ? "IP-CIDR6" : "IP-CIDR")},{cidr},DIRECT,no-resolve" is var r && !rules.Contains(r, CiCmp))
                    rules.Add(r);
            foreach (var proc in ModelNormalizers.NormalizeTunBypassProcesses(s.TunBypassProcesses)) {
                hasProc = true;
                rules.Add($"{(proc.Contains('\\') || proc.Contains('/') ? "PROCESS-PATH" : "PROCESS-NAME")},{proc},DIRECT");
            }
            foreach (var dom in ModelNormalizers.NormalizeTunBypassDomains(s.TunBypassDomains))
                if (dom.Contains('*') && !(dom.StartsWith("*.", Ord) && !dom.AsSpan(2).Contains('*')))
                    rules.Add($"DOMAIN-WILDCARD,{dom},DIRECT");
                else if (dom.TrimStart(".*+") is { Length: > 0 } clean)
                    rules.Add($"DOMAIN-SUFFIX,{clean},DIRECT");
        }
        Dictionary<string, string> resolvedTargets = new(targets.Count + overrides.Count + 5, CiCmp);
        foreach (var t in targets) resolvedTargets[t] = MapRuleTargetSpan(t.AsSpan(), overrides, targets, forceProxy, sourceTerm);
        foreach (var k in overrides.Keys) resolvedTargets[k] = MapRuleTargetSpan(k.AsSpan(), overrides, targets, forceProxy, sourceTerm);
        resolvedTargets[AC.ProxyGroup] = AC.ProxyGroup;
        resolvedTargets.TryAdd("Auto", AC.AutoGroup);
        resolvedTargets.TryAdd("Smart", AC.SmartGroup);
        resolvedTargets.TryAdd("Fallback", AC.FallbackGroup);
        resolvedTargets["DIRECT"] = "DIRECT";
        resolvedTargets["REJECT"] = "REJECT";
        resolvedTargets["REJECT-DROP"] = "REJECT";
        resolvedTargets["BLOCK"] = "REJECT";
        var provs = ruleProviders.GetAlternateLookup<ReadOnlySpan<char>>();
        var tgts = resolvedTargets.GetAlternateLookup<ReadOnlySpan<char>>();
        string lastR1 = "", lastM1 = "", lastR2 = "", lastM2 = "";
        string? extraFinalRule = null;
        foreach (var raw in extraRules) {
            if (ConvertClashRuleLine(raw, tgts, provs, hasGeoData, ref hasProc, ref lastR1, ref lastM1, ref lastR2, ref lastM2) is not { } c)
                continue;
            if (c.Length >= 6 && c[0] == 'M' && c.StartsWith("MATCH,", Ord)) extraFinalRule ??= c;
            else rules.Add(c);
        }
        if (mainPrependRules is { Count: > 0 }) {
            foreach (var raw in mainPrependRules) {
                if (ConvertClashRuleLine(raw, tgts, provs, hasGeoData, ref hasProc, ref lastR1, ref lastM1, ref lastR2, ref lastM2)
                    is not { } c)
                    continue;
                if (c.Length >= 6 && c[0] == 'M' && c.StartsWith("MATCH,", Ord)) extraFinalRule ??= c;
                else rules.Add(c);
            }
        }
        if (s.BlockQuic && hasGeoData && "AND,((NETWORK,UDP),(DST-PORT,443),(NOT,((GEOSITE,cn)))),REJECT" is var quic
            && !rules.Contains(quic, CiCmp))
            rules.Add(quic);
        var finalRule = extraFinalRule ?? $"MATCH,{AC.ProxyGroup}";
        if (s.UseBuiltinRules || clashRules.Count == 0) {
            if (hasGeoData) rules.AddRange(["GEOSITE,category-ads-all,REJECT", "GEOSITE,cn,DIRECT", "GEOIP,CN,DIRECT"]);
        } else if (clashRules is List<string> cl) {
            foreach (var raw in CollectionsMarshal.AsSpan(cl)) {
                if (ConvertClashRuleLine(raw, tgts, provs, hasGeoData, ref hasProc, ref lastR1, ref lastM1, ref lastR2, ref lastM2) is not { } c)
                    continue;
                if (c.Length >= 6 && c[0] == 'M' && c.StartsWith("MATCH,", Ord)) { if (extraFinalRule == null) finalRule = c; } else rules.Add(c);
            }
        } else {
            foreach (var raw in clashRules) {
                if (ConvertClashRuleLine(raw, tgts, provs, hasGeoData, ref hasProc, ref lastR1, ref lastM1, ref lastR2, ref lastM2) is not { } c)
                    continue;
                if (c.Length >= 6 && c[0] == 'M' && c.StartsWith("MATCH,", Ord)) { if (extraFinalRule == null) finalRule = c; } else rules.Add(c);
            }
        }
        if (mainAppendRules is { Count: > 0 }) {
            foreach (var raw in mainAppendRules) {
                if (ConvertClashRuleLine(raw, tgts, provs, hasGeoData, ref hasProc, ref lastR1, ref lastM1, ref lastR2, ref lastM2)
                    is not { } c)
                    continue;
                if (c.Length >= 6 && c[0] == 'M' && c.StartsWith("MATCH,", Ord)) { if (extraFinalRule == null) finalRule = c; } else rules.Add(c);
            }
        }
        rules.Add(finalRule);
        return (rules, hasProc);
    }

    private static bool IsGeoRuleType(string t) => t is "GEOIP" or "GEOSITE" or "SRC-GEOIP" or "IP-ASN" or "SRC-IP-ASN";
    private static ReadOnlySpan<char> TrimFast(ReadOnlySpan<char> s) =>
        s.Length > 0 && !char.IsWhiteSpace(s[0]) && !char.IsWhiteSpace(s[^1]) ? s : s.Trim();

    private static bool ValidateLogicalPayload(
        string kind, ReadOnlySpan<char> payload, HashSet<string>.AlternateLookup<ReadOnlySpan<char>> provs,
        bool hasGeo, int depth = 0) {
        if (depth > 8 || payload.Length < 2 || payload[0] != '(' || payload[^1] != ')') return false;
        var inner = payload[1..^1].Trim();
        int count = 0, i = 0;
        while (i < inner.Length) {
            while (i < inner.Length && (inner[i] == ',' || char.IsWhiteSpace(inner[i]))) i++;
            if (i >= inner.Length) break;
            var close = FindMatchingParen(inner, i);
            if (close < 0) return false;
            var child = inner[(i + 1)..close].Trim();
            if (child.IsEmpty || (++count > 1 && kind == "NOT") || child.IndexOf(',') is not (> 0 and var c)) return false;
            ReadOnlySpan<char> stSpan = child[..c].Trim(), sRest = child[(c + 1)..].Trim();
            if (stSpan.IsEmpty || sRest.IsEmpty) return false;
            var sub = NormalizeKnownRuleType(stSpan);
            if (sub is "AND" or "OR" or "NOT") {
                if (!ValidateLogicalPayload(sub, sRest, provs, hasGeo, depth + 1)) return false;
            } else if ((sRest.IndexOf(',') is >= 0 and var sc ? sRest[..sc] : sRest).Trim() is var sp
                && (sp.IsEmpty || (!hasGeo && IsGeoRuleType(sub)) || (sub == "RULE-SET" && !provs.Contains(sp)))) {
                return false;
            }
            i = close + 1;
        }
        return count > 0 && (kind != "NOT" || count == 1);
    }

    private static string? ConvertClashRuleLine(
        string raw, Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> tgts,
        HashSet<string>.AlternateLookup<ReadOnlySpan<char>> provs, bool hasGeo, ref bool hasProc,
        ref string lastR1, ref string lastM1, ref string lastR2, ref string lastM2) {
        if (string.IsNullOrEmpty(raw)) return null;
        var text = TrimFast(raw.AsSpan());
        if (text.IsEmpty) return null;
        var fc = text.IndexOf(',');
        if (fc <= 0 || TrimFast(text[..fc]) is not { IsEmpty: false } typeSpan) return null;
        var type = NormalizeKnownRuleType(typeSpan, out var exactType);
        if (!hasGeo && IsGeoRuleType(type)) return null;
        if (type is not ("MATCH" or "FINAL" or "AND" or "OR" or "NOT") && !type.EndsWith("-REGEX", Ord)) {
            var rest = text[(fc + 1)..];
            var sc = rest.IndexOf(',');
            if (sc <= 0 || TrimFast(rest[..sc]) is not { IsEmpty: false } ps || (type == "RULE-SET" && !provs.Contains(ps))) return null;
            hasProc |= type[0] == 'P' && type.StartsWith("PROCESS-", Ord);
            var after = rest[(sc + 1)..];
            var tc = after.IndexOf(',');
            var rawTgt = TrimFast(tc >= 0 ? after[..tc] : after);
            if (rawTgt.IsEmpty) return null;
            string mapped;
            if (lastR1.Length > 0 && rawTgt.SequenceEqual(lastR1)) mapped = lastM1;
            else if (lastR2.Length > 0 && rawTgt.SequenceEqual(lastR2)) mapped = lastM2;
            else {
                mapped = tgts.TryGetValue(rawTgt, out var res) ? res : AC.ProxyGroup;
                (lastR2, lastM2) = (lastR1, lastM1);
                lastR1 = rawTgt.SequenceEqual(mapped) ? mapped : rawTgt.ToString();
                lastM1 = mapped;
            }
            if (text.Length == raw.Length && typeSpan.Length == fc && (exactType || typeSpan.SequenceEqual(type)) && ps.Length == sc
                && rawTgt.SequenceEqual(mapped) && (tc < 0 ? rawTgt.Length == after.Length
                    : rawTgt.Length == tc && after[(tc + 1)..] is { Length: > 0 } ex && !ex.ContainsAny(',', ' ', '\t')))
                return raw;
            return FormatClashRule(type, ps, mapped, tc < 0 ? null : ParseExtraTokens(after[(tc + 1)..]));
        }
        if (!TrySplitClashRule(text, out type, out var payload, out var rawTarget, out var extras)) return null;
        var resolved = tgts.TryGetValue(rawTarget.AsSpan().Trim(), out var m) ? m : AC.ProxyGroup;
        if (type is "MATCH" or "FINAL") return $"MATCH,{resolved}";
        if (type is "AND" or "OR" or "NOT") {
            if (!ValidateLogicalPayload(type, payload, provs, hasGeo)) return null;
            hasProc |= payload.Contains("PROCESS-NAME", Ci) || payload.Contains("PROCESS-PATH", Ci);
            return $"{type},{payload},{resolved}";
        }
        hasProc |= type.StartsWith("PROCESS-", Ord);
        return FormatClashRule(type, payload, resolved, extras);
    }

    private static string MapRuleTargetSpan(
        ReadOnlySpan<char> rawTarget, Dictionary<string, string> ov, HashSet<string> tgts,
        bool forceProxy = false, Dictionary<string, string>? sourceTerm = null) {
        var t = rawTarget.Trim();
        if (t.Equals("DIRECT", Ci)) return "DIRECT";
        if (t.Equals("REJECT", Ci) || t.Equals("REJECT-DROP", Ci) || t.Equals("BLOCK", Ci)) return "REJECT";
        var tl = tgts.GetAlternateLookup<ReadOnlySpan<char>>();
        if (ov.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(t, out var mode)) {
            if (mode == "direct") return "DIRECT";
            if (mode == "reject") return "REJECT";
            if (mode == "proxy") return AC.ProxyGroup;
        }
        if (forceProxy)
            return sourceTerm != null && sourceTerm.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(t, out var st)
                ? st : AC.ProxyGroup;
        return tl.TryGetValue(t, out var matched) ? matched : AC.ProxyGroup;
    }

    public static Dictionary<string, string> BuildEffectiveOverrides(
        IReadOnlyList<PolicyGroup> preparedGroups, IReadOnlyDictionary<string, string>? overrides,
        IReadOnlyList<string>? clashRules = null, string? profileName = null,
        IReadOnlyDictionary<string, string>? inferredModes = null) {
        var inferred = inferredModes ?? PolicyGroupNormalizer.InferRuleGroupModes(preparedGroups, clashRules, profileName);
        Dictionary<string, string> dict = new(OrdCmp);
        foreach (var g in preparedGroups) {
            if (inferred.TryGetValue(g.Name, out var inf) && inf != "source") dict[g.Name] = inf;
            if (overrides != null && overrides.TryGetValue(g.Name, out var m) && m is "source" or "proxy" or "direct" or "reject")
                dict[g.Name] = m;
        }
        return dict;
    }

    private static Dictionary<string, RuleProviderDef> NormalizeRuleProviders(
        IReadOnlyDictionary<string, RuleProviderDef> input, Dictionary<string, string> overrides, HashSet<string> targets,
        bool forceProxy = false, Dictionary<string, string>? sourceTerm = null) {
        Dictionary<string, RuleProviderDef> outMap = new(OrdCmp);
        foreach (var (name, p) in input) {
            if (p == null || string.IsNullOrWhiteSpace(name) || name.Length > 256 || name.IndexOfAny(['\r', '\n', ',']) >= 0
                || !EqI(p.Type, "http"))
                continue;
            var beh = (p.Behavior ?? "").Trim().ToLowerInvariant();
            var fmt = (p.Format ?? "").Trim().ToLowerInvariant();
            var url = (p.Url ?? "").Trim();
            if (beh is not ("domain" or "ipcidr" or "classical") || fmt is not ("yaml" or "text" or "mrs")
                || (fmt == "mrs" && beh == "classical") || !Uri.TryCreate(url, UriKind.Absolute, out var u)
                || u.Scheme is not ("http" or "https"))
                continue;
            outMap[name] = new() {
                Type = "http", Behavior = beh, Url = url, Format = fmt,
                Interval = p.Interval is > 0 ? p.Interval : null, Path = ProxyProviderValidator.SafeProviderPath(p.Path),
                Proxy = string.IsNullOrWhiteSpace(p.Proxy) ? null
                    : MapRuleTargetSpan(p.Proxy.AsSpan(), overrides, targets, forceProxy, sourceTerm)
            };
        }
        return outMap;
    }
}
