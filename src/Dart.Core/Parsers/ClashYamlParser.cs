using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Serialization;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;
using SC = System.StringComparer;

namespace Dart.Core.Parsers;

public sealed class ParsedClashDocument {
    public bool IsClash { get; init; }
    public YamlDiagnostic? SyntaxError { get; init; }
    public List<ProxyNode> Nodes { get; init; } = [];
    public List<PolicyGroup> PolicyGroups { get; init; } = [];
    public List<string> Rules { get; init; } = [];
    public Dictionary<string, RuleProviderDef> RuleProviders { get; init; } = new(SC.Ordinal);
    public Dictionary<string, Dictionary<string, JsonElement>> ProxyProviders { get; init; } = new(SC.Ordinal);
    public Dictionary<string, List<string>> Hosts { get; init; } = new(SC.Ordinal);
    public ProfileDnsConfig? Dns { get; init; }
    public NodeDropDiagnostics Diagnostics { get; init; } = new() { Source = "import" };
}

public static class ClashYamlParser {
    public const int MaxMergedYamlParsingEvents = 4_000_000;
    private const StringComparison Ord = StringComparison.Ordinal, Ci = StringComparison.OrdinalIgnoreCase;
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> AlwaysStringLookup = (
        "name server password uuid short-id public-key username auth auth-str obfs obfs-password sni servername " +
        "cipher path host grpc-service-name flow network udp-relay-mode udp_relay_mode token private-key pre-shared-key " +
        "fingerprint client-fingerprint")
        .Split(' ').ToFrozenSet(SC.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();
    private static readonly SearchValues<char> RuleSpecialChars = SearchValues.Create("\t:#");
    private static readonly SearchValues<char> FlowStopChars = SearchValues.Create(",}]");
    private static readonly SearchValues<char> BlockPlainBad = SearchValues.Create("\t&*!|>?%@`");
    private static readonly JsonElement EmptyJsonObj = CreateEmptyJsonObj();
    private static JsonElement CreateEmptyJsonObj() { using var d = JsonDocument.Parse("{}"); return d.RootElement.Clone(); }
    private struct BlockFrame {
        public int Indent;
        public bool IsArray, ForceStr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<char> ReadNextLine(ReadOnlySpan<char> span, int pos, out int nextPos) {
        int len = span.Length, nl = span[pos..].IndexOfAny('\r', '\n'), lineEnd = nl >= 0 ? pos + nl : len;
        nextPos = nl < 0 ? len : lineEnd + (lineEnd + 1 < len && span[lineEnd] == '\r' && span[lineEnd + 1] == '\n' ? 2 : 1);
        var line = span[pos..lineEnd];
        return pos == 0 && line.Length > 0 && line[0] == '\uFEFF' ? line[1..] : line;
    }

    public static ParsedClashDocument Parse(string yamlText) {
        if (string.IsNullOrWhiteSpace(yamlText)) return new();
        var hasFast = TryExtractSimpleTopLevelRules(yamlText, out var fastRules, out var yamlForDom);
        var srcForProxies = hasFast ? yamlForDom : yamlText;
        JsonElement fastProxies = default;
        var yamlWithoutProxies = "";
        var hasFastProxies = !HasPotentialYamlMergeKey(srcForProxies)
            && TryExtractSimpleTopLevelProxies(srcForProxies, out fastProxies, out yamlWithoutProxies);
        var domSrc = hasFastProxies ? yamlWithoutProxies : srcForProxies;
        JsonElement retained = default;
        JsonDocument? metaDoc = null;
        if (!(hasFastProxies && string.IsNullOrWhiteSpace(domSrc))
            && !TryStreamParse(domSrc, hasFast, hasFastProxies, out retained, out metaDoc)) {
            hasFastProxies = false;
            if (!TryStreamParse(srcForProxies, hasFast, false, out retained, out metaDoc)
                && (!hasFast || !TryStreamParse(yamlText, hasFast = false, false, out retained, out metaDoc))) {
                var root = hasFast ? TryLoadRootMapping(yamlForDom, out var _) : null;
                if (root == null) {
                    hasFast = false;
                    if ((root = TryLoadRootMapping(yamlText, out var yamlEx)) == null)
                        return yamlEx != null ? new() { SyntaxError = YamlEditorSupport.FromYamlException(yamlEx, isEn: true) } : new();
                }
                using (var d = YamlSubsetToJsonDoc(root, static k => k is "proxies" or "proxy-providers"))
                    retained = d.RootElement.Clone();
                metaDoc = YamlSubsetToJsonDoc(root, k =>
                    k is "global-client-fingerprint" or "proxy-groups" or "rule-providers" or "hosts" or "dns"
                    || (!hasFast && k == "rules"));
            }
        }
        using var _ = metaDoc;
        var hasRetainedObj = retained.ValueKind == JsonValueKind.Object;
        var hasProxies = hasFastProxies || (hasRetainedObj
            && retained.TryGetProperty("proxies", out var domProxiesEl) && domProxiesEl.ValueKind == JsonValueKind.Array);
        var proxiesEl = hasFastProxies ? fastProxies : (hasProxies ? retained.GetProperty("proxies") : default);
        var providers = hasRetainedObj ? ProxyProviderValidator.NormalizeProxyProviders(ParseProxyProviders(retained)) : [];
        if (!hasProxies && providers.Count == 0) return new();
        var meta = metaDoc != null ? metaDoc.RootElement : EmptyJsonObj;
        var legacyFp = NullIfEmpty(JStr(meta, "global-client-fingerprint").Trim()) is { Length: <= 64 } fp
            && fp.IndexOfAny(['\r', '\n']) < 0 ? fp : null;
        List<ProxyNode> nodes = hasProxies ? new(proxiesEl.GetArrayLength()) : [];
        var diag = new NodeDropDiagnostics { Source = "import" };
        if (hasProxies) {
            var itemIdx = 0;
            foreach (var x in proxiesEl.EnumerateArray()) {
                itemIdx++;
                if (x.ValueKind != JsonValueKind.Object) {
                    diag.Record(itemIdx, $"proxy #{itemIdx}", "invalid-entry");
                    continue;
                }
                if (HydrateProxyNode(x, legacyFp, out var skipReason, out var skipLabel) is { } nd) nodes.Add(nd);
                else diag.Record(itemIdx, string.IsNullOrWhiteSpace(skipLabel) ? $"proxy #{itemIdx}" : skipLabel, skipReason ?? "invalid-entry");
            }
        }
        SubscriptionService.DeduplicateNodeNames(nodes);
        var nodeNames = new List<string>(nodes.Count);
        foreach (var n in nodes) nodeNames.Add(n.Name);
        return new() {
            IsClash = true, Nodes = nodes,
            PolicyGroups = PolicyGroupNormalizer.NormalizePolicyGroups(
                ParseRawPolicyGroups(meta), nodeNames, providers.Count > 0 ? [.. providers.Keys] : []),
            Rules = hasFast ? fastRules : (JStrList(meta, "rules") ?? []), RuleProviders = ParseRuleProviders(meta),
            ProxyProviders = providers, Hosts = ParseStringListMap(meta, "hosts", 4096, 64), Dns = ParseDns(meta),
            Diagnostics = diag
        };
    }

    public static (Dictionary<string, List<string>> Hosts, ProfileDnsConfig? Dns) ParseHostsAndDns(string? yamlText) {
        if (string.IsNullOrWhiteSpace(yamlText) || !HasTopLevelHostsOrDns(yamlText)) return (new(SC.Ordinal), null);
        if (TryStreamSubsetToJsonDoc(yamlText, static k => k is "hosts" or "dns", out var sDoc))
            using (sDoc) return (ParseStringListMap(sDoc.RootElement, "hosts", 4096, 64), ParseDns(sDoc.RootElement));
        if (TryLoadRootMapping(yamlText, out _) is not { } root) return (new(SC.Ordinal), null);
        using var doc = YamlSubsetToJsonDoc(root, static k => k is "hosts" or "dns");
        return (ParseStringListMap(doc.RootElement, "hosts", 4096, 64), ParseDns(doc.RootElement));
    }

    private static bool TryStreamParse(string yaml, bool hasFastRules, bool hasFastProxies,
        out JsonElement retained, out JsonDocument? metaDoc) {
        (retained, metaDoc) = (default, null);
        if (HasPotentialYamlMergeKey(yaml)) return false;
        using var rBuf = new PooledBufferWriter<byte>(8192);
        using var mBuf = new PooledBufferWriter<byte>(8192);
        try {
            using (var wr = new Utf8JsonWriter(rBuf))
            using (var wm = new Utf8JsonWriter(mBuf)) {
                wr.WriteStartObject(); wm.WriteStartObject();
                if (!StreamRootMapping(yaml, k => (k == "proxy-providers" || (!hasFastProxies && k == "proxies")) ? wr
                    : k is "global-client-fingerprint" or "proxy-groups" or "rule-providers" or "hosts" or "dns"
                        || (!hasFastRules && k == "rules") ? wm : null))
                    return false;
                wr.WriteEndObject(); wm.WriteEndObject();
            }
            using (var rd = JsonDocument.Parse(rBuf.WrittenMemory)) retained = rd.RootElement.Clone();
            metaDoc = JsonDocument.Parse(mBuf.WrittenSpan.ToArray());
            return true;
        } catch {
            metaDoc?.Dispose(); metaDoc = null;
            return false;
        }
    }

    // Fast zero-YamlDotNet slicer for plain top-level `proxies:` blocks (flow `{...}` and simple indented block items).
    private static bool TryExtractSimpleTopLevelProxies(string yamlText, out JsonElement proxiesEl, out string strippedYaml) {
        (proxiesEl, strippedYaml) = (default, "");
        var span = yamlText.AsSpan();
        int pos = 0, len = span.Length, blockStart = -1, blockEnd = -1, itemInd = -1, sp = 0, count = 0, pendInd = -1;
        using var pBuf = new PooledBufferWriter<byte>(16384);
        Span<BlockFrame> frames = stackalloc BlockFrame[12];
        ReadOnlySpan<char> pendKey = default;
        var pendForce = false;
        static void FlushPend(Utf8JsonWriter w, ref ReadOnlySpan<char> pk) {
            if (pk.IsEmpty) return;
            w.WritePropertyName(pk); w.WriteNullValue();
            pk = default;
        }
        static void CloseTo(Utf8JsonWriter w, Span<BlockFrame> fs, ref int top, int target) {
            while (top > target) { if (fs[--top].IsArray) w.WriteEndArray(); else w.WriteEndObject(); }
        }
        try {
            using (var w = new Utf8JsonWriter(pBuf)) {
                w.WriteStartArray();
                while (pos < len) {
                    int ls = pos;
                    var line = ReadNextLine(span, ls, out var nextPos);
                    if (blockStart < 0) {
                        if (!line.IsEmpty && line[0] is not (' ' or '\t' or '#') && TryMatchKeyHeader(line, "proxies", out var aft)) {
                            if (aft.Trim() is { IsEmpty: false } rem && rem[0] != '#') return false;
                            (blockStart, blockEnd) = (ls, nextPos);
                        }
                    } else if (blockEnd == ls) {
                        if (line.IsEmpty || line[0] == '#') { blockEnd = pos = nextPos; continue; }
                        if (line.StartsWith("---", Ord) || line.StartsWith("...", Ord)) return false;
                        if (line[0] is not (' ' or '\t' or '-')) {
                            if (TryMatchKeyHeader(line, "proxies", out _)) return false;
                            pos = nextPos; continue;
                        }
                        int ind = 0;
                        while (ind < line.Length && line[ind] == ' ') ind++;
                        if (ind < line.Length && line[ind] == '\t') return false;
                        var c = line[ind..];
                        if (c.IsEmpty || c[0] == '#') { blockEnd = pos = nextPos; continue; }
                        if (itemInd < 0) { if (!c.StartsWith("- ", Ord)) return false; itemInd = ind; }
                        if (ind < itemInd) return false;
                        if (ind == itemInd) {
                            if (!c.StartsWith("- ", Ord)) return false;
                            FlushPend(w, ref pendKey); CloseTo(w, frames, ref sp, 0);
                            var body = c[2..];
                            int ex = 0;
                            while (ex < body.Length && body[ex] == ' ') ex++;
                            body = body[ex..];
                            if (body.IsEmpty || body[0] == '#') return false;
                            if (body[0] == '{') {
                                int fi = 0;
                                if (!TryWriteFlowContainer(body, ref fi, w, 2, false, false)) return false;
                                SkipSp(body, ref fi);
                                if (fi < body.Length && body[fi] != '#') return false;
                            } else {
                                int pInd = ind + 2 + ex;
                                w.WriteStartObject(); frames[sp++] = new() { Indent = pInd };
                                if (!TryEmitBlockKv(body, pInd, false, w, ref pendKey, ref pendInd, ref pendForce)) return false;
                            }
                            count++;
                        } else {
                            if (sp == 0) return false;
                            if (!pendKey.IsEmpty) {
                                if (ind <= pendInd) FlushPend(w, ref pendKey);
                                else {
                                    if (sp >= frames.Length) return false;
                                    w.WritePropertyName(pendKey);
                                    var pf = pendForce; pendKey = default;
                                    var isArr = c.StartsWith("- ", Ord);
                                    if (isArr) w.WriteStartArray(); else w.WriteStartObject();
                                    frames[sp++] = new() { Indent = ind, IsArray = isArr, ForceStr = pf };
                                    var ok = isArr ? TryEmitBlockItem(c[2..].TrimStart(), w, pf)
                                        : TryEmitBlockKv(c, ind, pf, w, ref pendKey, ref pendInd, ref pendForce);
                                    if (!ok) return false;
                                    blockEnd = pos = nextPos; continue;
                                }
                            }
                            while (sp > 1 && ind < frames[sp - 1].Indent) CloseTo(w, frames, ref sp, sp - 1);
                            if (ind != frames[sp - 1].Indent) return false;
                            var top = frames[sp - 1];
                            if (top.IsArray ? (!c.StartsWith("- ", Ord) || !TryEmitBlockItem(c[2..].TrimStart(), w, top.ForceStr))
                                : !TryEmitBlockKv(c, ind, top.ForceStr, w, ref pendKey, ref pendInd, ref pendForce))
                                return false;
                        }
                        blockEnd = nextPos;
                    } else if (!line.IsEmpty && line[0] is not (' ' or '\t' or '#') && TryMatchKeyHeader(line, "proxies", out _)) {
                        return false;
                    }
                    pos = nextPos;
                }
                if (blockStart < 0 || count == 0) return false;
                FlushPend(w, ref pendKey); CloseTo(w, frames, ref sp, 0);
                w.WriteEndArray();
            }
            using (var rd = JsonDocument.Parse(pBuf.WrittenMemory)) proxiesEl = rd.RootElement.Clone();
            strippedYaml = string.Concat(span[..blockStart], span[blockEnd..]);
            return true;
        } catch { return false; }
    }

    private static void SkipSp(ReadOnlySpan<char> s, ref int i) { while (i < s.Length && s[i] == ' ') i++; }
    private static bool IsBadKey(ReadOnlySpan<char> k) => k.IsEmpty || k.SequenceEqual("<<")
        || k.SequenceEqual("__proto__") || k.SequenceEqual("prototype") || k.SequenceEqual("constructor");

    private static bool TryEmitBlockKv(ReadOnlySpan<char> line, int ind, bool forceStr, Utf8JsonWriter w,
        ref ReadOnlySpan<char> pendKey, ref int pendInd, ref bool pendForce) {
        int i = 0;
        if (!TryReadKeyRange(line, ref i, out var ks, out var kl)) return false;
        var key = line.Slice(ks, kl);
        if (IsBadKey(key)) return false;
        SkipSp(line, ref i);
        if (i >= line.Length || line[i++] != ':' || (i < line.Length && line[i] is not (' ' or '\t'))) return false;
        SkipSp(line, ref i);
        if (i >= line.Length || line[i] == '#') {
            pendKey = key; (pendInd, pendForce) = (ind, forceStr || key.Equals("headers", Ci));
            return true;
        }
        w.WritePropertyName(key);
        return TryEmitInlineVal(line[i..], w, key, forceStr, 3);
    }

    private static bool TryEmitBlockItem(ReadOnlySpan<char> val, Utf8JsonWriter w, bool forceStr) =>
        !val.IsEmpty && val[0] != '#' && TryEmitInlineVal(val, w, default, forceStr, 4);

    private static bool TryEmitInlineVal(ReadOnlySpan<char> v, Utf8JsonWriter w, ReadOnlySpan<char> prop, bool forceStr, int depth) {
        if (v[0] is '{' or '[' or '"' or '\'') {
            int i = 0;
            bool ok = v[0] is '{' or '['
                ? TryWriteFlowContainer(v, ref i, w, depth, v[0] == '[', forceStr || (v[0] == '{' && prop.Equals("headers", Ci)))
                : TryWriteQuoted(v, ref i, w);
            if (!ok) return false;
            SkipSp(v, ref i);
            return i >= v.Length || v[i] == '#';
        }
        if (v.IndexOfAny(BlockPlainBad) >= 0) return false;
        if (v.IndexOf(" #", Ord) is >= 0 and var ci) v = v[..ci];
        v = v.TrimEnd(' ');
        if (v.IsEmpty || v[^1] == ':' || v.Contains(": ", Ord)) return false;
        WriteScalarSpan(w, v, ScalarStyle.Plain, prop, forceStr);
        return true;
    }

    private static bool TryWriteFlowContainer(ReadOnlySpan<char> s, ref int i, Utf8JsonWriter w, int depth, bool isArr, bool forceStr) {
        char open = isArr ? '[' : '{', close = isArr ? ']' : '}';
        if (depth > 24 || i >= s.Length || s[i++] != open) return false;
        if (isArr) w.WriteStartArray(); else w.WriteStartObject();
        while (true) {
            SkipSp(s, ref i);
            if (i >= s.Length) return false;
            if (s[i] == close) {
                i++;
                if (isArr) w.WriteEndArray(); else w.WriteEndObject();
                return true;
            }
            ReadOnlySpan<char> key = default;
            if (!isArr) {
                if (!TryReadKeyRange(s, ref i, out var ks, out var kl)) return false;
                key = s.Slice(ks, kl);
                if (IsBadKey(key)) return false;
                SkipSp(s, ref i);
                if (i >= s.Length || s[i++] != ':') return false;
                w.WritePropertyName(key); SkipSp(s, ref i);
            }
            if (!TryWriteFlowVal(s, ref i, w, depth + 1, key, forceStr)) return false;
            SkipSp(s, ref i);
            if (i >= s.Length) return false;
            if (s[i] == ',') { i++; continue; }
            if (s[i] == close) {
                i++;
                if (isArr) w.WriteEndArray(); else w.WriteEndObject();
                return true;
            }
            return false;
        }
    }

    private static bool TryWriteFlowVal(ReadOnlySpan<char> s, ref int i, Utf8JsonWriter w, int depth, ReadOnlySpan<char> prop, bool forceStr) {
        if (i >= s.Length) return false;
        if (s[i] is '{' or '[')
            return TryWriteFlowContainer(s, ref i, w, depth, s[i] == '[', forceStr || (s[i] == '{' && prop.Equals("headers", Ci)));
        if (s[i] is '"' or '\'') return TryWriteQuoted(s, ref i, w);
        int st = i, rel = s[i..].IndexOfAny(FlowStopChars);
        if (rel < 0) return false;
        i += rel;
        var v = s[st..i].TrimEnd(' ');
        if (v.IndexOfAny(BlockPlainBad) >= 0 || v.Contains(": ", Ord) || v.Contains(" #", Ord) || (v.Length > 0 && v[^1] == ':'))
            return false;
        WriteScalarSpan(w, v, ScalarStyle.Plain, prop, forceStr);
        return true;
    }

    private static bool TryReadKeyRange(ReadOnlySpan<char> s, ref int i, out int ks, out int kl) {
        ks = kl = 0;
        if (i >= s.Length) return false;
        if (s[i] is '"' or '\'') {
            char q = s[i++]; int st = i;
            while (i < s.Length && s[i] != q) { if (s[i] == '\\' && q == '"') return false; i++; }
            if (i >= s.Length || (q == '\'' && i + 1 < s.Length && s[i + 1] == '\'')) return false;
            (ks, kl) = (st, i++ - st);
            return true;
        }
        int start = i;
        while (i < s.Length && s[i] != ':' && s[i] is not (',' or '{' or '}' or '[' or ']' or '\t')) i++;
        int end = i;
        while (end > start && s[end - 1] == ' ') end--;
        (ks, kl) = (start, end - start);
        return kl > 0 && s.Slice(ks, kl).IndexOfAny(BlockPlainBad) < 0;
    }

    private static bool TryWriteQuoted(ReadOnlySpan<char> s, ref int i, Utf8JsonWriter w) {
        char q = s[i++]; int st = i;
        if (q == '\'') {
            int cl = s[i..].IndexOf('\'');
            if (cl < 0) return false;
            i += cl + 1;
            if (i < s.Length && s[i] == '\'') return false;
            w.WriteStringValue(s[st..(st + cl)]);
            return true;
        }
        for (int end = i, hasEsc = 0; end < s.Length; end++) {
            if (s[end] == '\\') {
                hasEsc = 1;
                if (++end >= s.Length) return false;
                continue;
            }
            if (s[end] != '"') continue;
            i = end + 1;
            if (hasEsc == 0) { w.WriteStringValue(s[st..end]); return true; }
            Span<char> buf = stackalloc char[256];
            int len = 0;
            for (int k = st; k < end; k++) {
                if (len >= buf.Length) return false;
                if (s[k] != '\\') { buf[len++] = s[k]; continue; }
                if (++k >= end) return false;
                char u = s[k] switch { '"' => '"', '\\' => '\\', '/' => '/', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => '\0' };
                if (u == '\0') return false;
                buf[len++] = u;
            }
            w.WriteStringValue(buf[..len]);
            return true;
        }
        return false;
    }

    private static bool TryStreamSubsetToJsonDoc(string yaml, Func<string, bool> filter, out JsonDocument doc) {
        doc = null!;
        if (HasPotentialYamlMergeKey(yaml)) return false;
        using var buf = new PooledBufferWriter<byte>(4096);
        try {
            using (var w = new Utf8JsonWriter(buf)) {
                w.WriteStartObject();
                if (!StreamRootMapping(yaml, k => filter(k) ? w : null)) return false;
                w.WriteEndObject();
            }
            doc = JsonDocument.Parse(buf.WrittenSpan.ToArray());
            return true;
        } catch { return false; }
    }

    private static bool StreamRootMapping(string yaml, Func<string, Utf8JsonWriter?> selectWriter) {
        using var reader = new StringReader(yaml);
        var p = new Parser(reader);
        if (!p.MoveNext() || p.Current is not StreamStart || !p.MoveNext() || p.Current is not DocumentStart
            || !p.MoveNext() || p.Current is not MappingStart)
            return false;
        while (p.MoveNext() && p.Current is not MappingEnd) {
            if (p.Current is not Scalar ks) {
                if (p.Current is AnchorAlias || !SkipParserVal(p) || !p.MoveNext() || !SkipParserVal(p)) return false;
                continue;
            }
            var k = ks.Value;
            if (!p.MoveNext()) return false;
            if (selectWriter(k) is { } w) { w.WritePropertyName(k); if (!WriteParserVal(p, w, 1, k, false)) return false; } else if (!SkipParserVal(p)) return false;
        }
        if (p.Current is not MappingEnd) return false;
        while (p.MoveNext()) if (p.Current is AnchorAlias) return false;
        return true;
    }

    private static bool SkipParserVal(IParser p) {
        if (p.Current is Scalar) return true;
        if (p.Current is not (MappingStart or SequenceStart)) return false;
        for (var d = 1; d > 0;) {
            if (!p.MoveNext()) return false;
            if (p.Current is MappingStart or SequenceStart) d++;
            else if (p.Current is MappingEnd or SequenceEnd) d--;
            else if (p.Current is AnchorAlias) return false;
        }
        return true;
    }

    private static bool WriteParserVal(IParser p, Utf8JsonWriter w, int depth, string? prop, bool forceStr) {
        if (depth > 24) { w.WriteNullValue(); return SkipParserVal(p); }
        switch (p.Current) {
            case Scalar s:
                WriteScalarSpan(w, s.Value.AsSpan(), s.Style, prop.AsSpan(), forceStr);
                return true;
            case SequenceStart:
                w.WriteStartArray();
                int max = depth <= 1 ? 500_000 : 100_000, n = 0;
                while (p.MoveNext() && p.Current is not SequenceEnd)
                    if (n++ < max ? !WriteParserVal(p, w, depth + 1, null, forceStr) : !SkipParserVal(p)) return false;
                if (p.Current is not SequenceEnd) return false;
                w.WriteEndArray();
                return true;
            case MappingStart:
                var childForce = forceStr || string.Equals(prop, "headers", Ci);
                w.WriteStartObject();
                while (p.MoveNext() && p.Current is not MappingEnd) {
                    if (p.Current is not Scalar ks) {
                        if (p.Current is AnchorAlias || !SkipParserVal(p) || !p.MoveNext() || !SkipParserVal(p)) return false;
                        continue;
                    }
                    var kv = ks.Value;
                    if (!p.MoveNext()) return false;
                    if (!IsBadKey(kv.AsSpan())) { w.WritePropertyName(kv); if (!WriteParserVal(p, w, depth + 1, kv, childForce)) return false; } else if (!SkipParserVal(p)) return false;
                }
                if (p.Current is not MappingEnd) return false;
                w.WriteEndObject();
                return true;
            default: return false;
        }
    }

    private static YamlMappingNode? TryLoadRootMapping(string yamlText, out YamlException? yamlError) {
        yamlError = null;
        try {
            using var reader = new StringReader(yamlText);
            IParser p = new Parser(reader);
            if (HasPotentialYamlMergeKey(yamlText)) p = new MergingParser(p, MaxMergedYamlParsingEvents);
            var stream = new YamlStream();
            stream.Load(p);
            return stream.Documents.Count > 0 && stream.Documents[0].RootNode is YamlMappingNode m ? m : null;
        } catch (YamlException ex) {
            yamlError = ex;
            return null;
        } catch { return null; }
    }

    // Fast slicer for plain top-level `rules:` block sequences (bypasses 150k-300k YamlDotNet events on large rule lists).
    private static bool TryExtractSimpleTopLevelRules(string yamlText, out List<string> rules, out string strippedYaml) {
        (rules, strippedYaml) = ([], "");
        var span = yamlText.AsSpan();
        int pos = 0, len = span.Length, blockStart = -1, blockEnd = -1;
        while (pos < len) {
            var lineStart = pos;
            var line = ReadNextLine(span, lineStart, out var nextPos);
            if (blockStart < 0) {
                if (!line.IsEmpty && line[0] is not (' ' or '\t' or '#') && TryMatchKeyHeader(line, "rules", out var after)) {
                    if (after.Trim() is { IsEmpty: false } rem && rem[0] != '#') return false;
                    (blockStart, blockEnd) = (lineStart, nextPos);
                    rules = new List<string>(Math.Max(16, (len - blockStart) / 36));
                }
            } else if (blockEnd == lineStart) {
                if (line.IsEmpty || line[0] == '#') { blockEnd = pos = nextPos; continue; }
                if (line.StartsWith("---", Ord) || line.StartsWith("...", Ord)) return false;
                if (line[0] is not (' ' or '\t' or '-')) {
                    if (TryMatchKeyHeader(line, "rules", out _)) return false;
                    pos = nextPos; continue;
                }
                var trimmed = line.Trim();
                if (trimmed.IsEmpty || trimmed[0] == '#') { blockEnd = pos = nextPos; continue; }
                if (!trimmed.StartsWith("- ", Ord)) return false;
                var val = trimmed[2..].TrimStart();
                if (val.IsEmpty || val[0] is '&' or '*' or '[' or '{' or '|' or '>' or '!' or '?') return false;
                ReadOnlySpan<char> ext;
                if (val[0] is '\'' or '"') {
                    if (val.Length < 2 || val[^1] != val[0]
                        || (val[0] == '\'' ? val[1..^1].IndexOf('\'') >= 0 : val[1..^1].IndexOfAny('\\', '"') >= 0))
                        return false;
                    ext = val[1..^1].Trim();
                } else if (val.IndexOfAny(RuleSpecialChars) >= 0
                    && (val.Contains(" #", Ord) || val.Contains(": ", Ord) || val[^1] == ':' || val.IndexOf('\t') >= 0)) {
                    return false;
                } else ext = val.Trim();
                if (!ext.IsEmpty) rules.Add(ext.ToString());
                blockEnd = nextPos;
            } else if (!line.IsEmpty && line[0] is not (' ' or '\t' or '#') && TryMatchKeyHeader(line, "rules", out _)) {
                return false;
            }
            pos = nextPos;
        }
        if (blockStart < 0 || rules.Count == 0) return false;
        strippedYaml = string.Concat(span[..blockStart], span[blockEnd..]);
        return true;
    }

    internal static bool HasTopLevelHostsOrDns(string yamlText) {
        var saw = false;
        foreach (var raw in yamlText.AsSpan().EnumerateLines()) {
            var line = raw.Length > 0 && raw[0] == '\uFEFF' ? raw[1..] : raw;
            if (!saw && line.TrimStart() is { IsEmpty: false } first && (saw = true) && first[0] == '{')
                return ((string[])["\"hosts\"", "'hosts'", "hosts:", "\"dns\"", "'dns'", "dns:"])
                    .Any(k => yamlText.Contains(k, Ord));
            if (!line.IsEmpty && line[0] is not (' ' or '\t' or '#')
                && (TryMatchKeyHeader(line, "hosts", out _) || TryMatchKeyHeader(line, "dns", out _)))
                return true;
        }
        return false;
    }

    private static bool TryMatchKeyHeader(ReadOnlySpan<char> line, string key, out ReadOnlySpan<char> afterColon) {
        afterColon = [];
        var rest = line.StartsWith(key, Ord) ? line[key.Length..]
            : line.Length >= key.Length + 2 && line[0] is '\'' or '"' && line[1..].StartsWith(key, Ord)
                && line[key.Length + 1] == line[0] ? line[(key.Length + 2)..] : default;
        if (rest.IsEmpty) return false;
        var i = 0;
        while (i < rest.Length && rest[i] is ' ' or '\t') i++;
        if (i >= rest.Length || rest[i] != ':') return false;
        afterColon = rest[(i + 1)..];
        return true;
    }

    internal static bool HasPotentialYamlMergeKey(ReadOnlySpan<char> yaml) {
        for (int idx = 0, f; idx < yaml.Length && (f = yaml[idx..].IndexOf("<<", Ord)) >= 0; idx += f + 2) {
            var pos = idx + f + 2;
            if (pos < yaml.Length && yaml[pos] is '\'' or '"') pos++;
            while (pos < yaml.Length && yaml[pos] is ' ' or '\t') pos++;
            if (pos < yaml.Length && yaml[pos] == ':') return true;
        }
        return false;
    }

    private static int _hydrateObserverActive;
    private static readonly AsyncLocal<Action<string>?> _hydrateProxyNodeObserver = new();
    internal static Action<string>? HydrateProxyNodeObserverForTest {
        get => Volatile.Read(ref _hydrateObserverActive) != 0 ? _hydrateProxyNodeObserver.Value : null;
        set {
            var prev = _hydrateProxyNodeObserver.Value;
            _hydrateProxyNodeObserver.Value = value;
            if (prev == null && value != null) Interlocked.Increment(ref _hydrateObserverActive);
            else if (prev != null && value == null) Interlocked.Decrement(ref _hydrateObserverActive);
        }
    }

    internal static ProxyNode? HydrateProxyNode(JsonElement el, string? legacyFp) =>
        HydrateProxyNode(el, legacyFp, out _, out _);

    private static ProxyNode? HydrateProxyNode(JsonElement el, string? legacyFp, out string? skipReason, out string? skipLabel) {
        (skipReason, skipLabel) = (null, null);
        var raw = ToDict(el);
        string S(string k) => raw.TryGetValue(k, out var v) ? ScalarStr(v) ?? "" : "";
        string? N(string k) => NullIfEmpty(S(k));
        int? I(string k) => raw.TryGetValue(k, out var v) ? ElInt(v) : null;
        bool? B(string k) => raw.TryGetValue(k, out var v) ? ElBool(v) : null;
        JsonElement? Obj(string k) => raw.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;
        List<string>? StrList(string k) => raw.TryGetValue(k, out var v) ? ElStrList(v) : null;
        var rawName = S("name").Trim();
        if (Volatile.Read(ref _hydrateObserverActive) != 0) _hydrateProxyNodeObserver.Value?.Invoke(rawName);
        var rawType = S("type").Trim().ToLowerInvariant();
        var server = StripIpv6Brackets(S("server").Trim());
        var port = I("port") ?? 0;
        skipLabel = !string.IsNullOrEmpty(rawName) ? rawName : !string.IsNullOrEmpty(server) ? server : null;
        if (string.IsNullOrEmpty(rawType)) { skipReason = "missing-type"; return null; }
        if (string.IsNullOrEmpty(server)) { skipReason = "missing-server"; return null; }
        if (port is < 1 or > 65535) { skipReason = "invalid-port"; return null; }
        var fbSni = IPAddress.TryParse(server, out _) ? null : server;
        var dp = N("dialer-proxy") ?? N("detour");
        var n = new ProxyNode {
            Name = S("name").Trim(), Server = server, Port = port, Udp = B("udp"), RawProxy = raw,
            DialerProxy = dp != null && !dp.Equals("direct", Ci) ? dp : null
        };
        void Tls(bool sniFirst, bool fp, string? fb = null) {
            var (p1, p2) = sniFirst ? (S("sni"), S("servername")) : (S("servername"), S("sni"));
            (n.Servername, n.Alpn, n.SkipCertVerify) =
                (NonEmptyOr(p1, fb != null ? NonEmptyOr(p2, fb) : p2), StrList("alpn"), B("skip-cert-verify"));
            if (fp) n.ClientFingerprint = N("client-fingerprint");
        }
        void Transport(bool h2 = true) {
            n.Network = NonEmptyOr(S("network"), "tcp");
            if (Obj("ws-opts") is { } ws) {
                Dictionary<string, string>? hdrs = null;
                if (JObj(ws, "headers") is { } hEl) {
                    hdrs = new(SC.Ordinal);
                    foreach (var p in hEl.EnumerateObject())
                        if (!string.IsNullOrEmpty(p.Name) && ScalarStr(p.Value) is { } hv) hdrs[p.Name] = hv;
                }
                n.WsOpts = new() { Path = NonEmptyOr(JStr(ws, "path"), "/"), Headers = hdrs };
            }
            if (h2 && Obj("h2-opts") is { } o)
                n.H2Opts = new() { Path = NonEmptyOr(JStr(o, "path"), "/"), Host = JStrList(o, "host") };
            if (Obj("grpc-opts") is { } g)
                n.GrpcOpts = new() { ServiceName = NonEmptyOr(JStr(g, "grpc-service-name"), JStr(g, "serviceName")) };
        }
        switch (rawType) {
            case "ss" or "shadowsocks":
                (n.Type, n.Cipher, n.Password, n.Plugin) = ("ss", N("cipher"), S("password"), N("plugin"));
                if (Obj("plugin-opts") is { } po) n.PluginOpts = ToDict(po);
                break;
            case "vmess":
                (n.Type, n.Uuid, n.AlterId) = ("vmess", S("uuid"), I("alterId") ?? I("alterid") ?? 0);
                (n.Cipher, n.Tls) = (NonEmptyOr(S("cipher"), "auto"), B("tls") == true);
                Tls(false, true); Transport();
                break;
            case "vless":
                (n.Type, n.Uuid, n.Flow) = ("vless", S("uuid"), N("flow"));
                n.PacketEncoding = ProxyProtocolCatalog.NormalizePacketEncodingValue(S("packet-encoding"));
                if (Obj("reality-opts") is { } ro) n.Reality = new() { PublicKey = JStr(ro, "public-key"), ShortId = JStr(ro, "short-id") };
                n.Tls = B("tls") == true || !string.IsNullOrEmpty(n.Reality?.PublicKey);
                Tls(false, true); Transport();
                break;
            case "trojan":
                (n.Type, n.Password, n.Tls) = ("trojan", S("password"), true);
                Tls(true, true, fbSni); Transport(false);
                break;
            case "hysteria2" or "hy2":
                (n.Type, n.Password, n.Obfs, n.ObfsPassword, n.Up, n.Down) =
                    ("hysteria2", NonEmptyOr(S("password"), S("auth")), N("obfs"), N("obfs-password"), N("up"), N("down"));
                Tls(true, false);
                break;
            case "hysteria":
                (n.Type, n.AuthStr, n.Obfs, n.Up, n.Down) =
                    ("hysteria", NonEmptyOr(S("auth-str"), NonEmptyOr(S("auth_str"), S("auth"))), N("obfs"), N("up"), N("down"));
                Tls(true, false);
                break;
            case "anytls":
                (n.Type, n.Password, n.MinIdleSession, n.IdleCheck, n.IdleTimeout) =
                    ("anytls", S("password"), I("min-idle-session"), N("idle-session-check-interval"), N("idle-session-timeout"));
                Tls(true, true, fbSni);
                break;
            case "tuic":
                (n.Type, n.Uuid, n.Password) = ("tuic", S("uuid"), S("password"));
                Tls(true, false);
                n.CongestionControl = NonEmptyOr(S("congestion-controller"), NonEmptyOr(S("congestion-control"), "bbr"));
                n.UdpRelayMode = NonEmptyOr(S("udp-relay-mode"), "native");
                break;
            case "halo":
                (n.Type, n.Password, n.Obfs, n.ObfsPassword) = ("halo", S("password"), N("obfs"), N("obfs-password"));
                n.Flow = NullIfEmpty(S("flow").Trim().ToLowerInvariant());
                n.Network = NullIfEmpty(S("network").Trim().ToLowerInvariant());
                n.UdpRelayMode = NullIfEmpty((N("udp-relay-mode") ?? S("udp_relay_mode")).Trim().ToLowerInvariant());
                n.PortHopInterval = I("port-hop-interval") is >= 0 and var phi ? phi : null;
                Tls(true, false);
                var hWs = Obj("ws-opts");
                if (string.IsNullOrWhiteSpace(n.Servername) && hWs is { } wsEl && JObj(wsEl, "headers") is { } hdrEl)
                    foreach (var hpProp in hdrEl.EnumerateObject())
                        if (hpProp.Name.Equals("host", Ci) && NullIfEmpty(ScalarStr(hpProp.Value)?.Trim()) is { } hsni) {
                            n.Servername = hsni; break;
                        }
                n.Servername = NullIfEmpty(n.Servername?.Trim());
                var h2Obj = Obj("h2-opts");
                var hPath = h2Obj is { } ho ? JStr(ho, "path")
                    : Obj("http-opts") is { } htp ? JStrList(htp, "path")?.FirstOrDefault() ?? ""
                    : hWs is { } wsP ? JStr(wsP, "path") : "";
                if (hPath.Trim() is { Length: > 0 } hp && hp != "/")
                    n.H2Opts = new() { Path = hp, Host = h2Obj is { } h2h ? JStrList(h2h, "host") : null };
                break;
            case "socks5" or "socks":
                (n.Type, n.Username, n.Password) = ("socks5", N("username"), N("password"));
                break;
            case "http" or "https":
                (n.Type, n.Username, n.Password, n.Servername) = ("http", N("username"), N("password"), N("sni"));
                (n.Tls, n.SkipCertVerify) = (B("tls") == true || rawType == "https", B("skip-cert-verify"));
                break;
            default: n.Type = rawType; break;
        }
        if (!string.IsNullOrEmpty(legacyFp) && string.IsNullOrEmpty(n.ClientFingerprint)
            && (n.Type is "trojan" or "anytls" || (n.Type is "vless" or "vmess" && (n.Tls == true || n.Reality != null)))
            && (!raw.TryGetValue("client-fingerprint", out var fpEl) || fpEl.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(fpEl.GetString()))) {
            n.ClientFingerprint = legacyFp;
            raw["client-fingerprint"] = JsonSerializer.SerializeToElement(legacyFp, DartJsonContext.Compact.String);
        }
        return n;
    }

    internal static PolicyGroup ParsePolicyGroupFromElement(JsonElement m) {
        string? N(string k) => NullIfEmpty(JStr(m, k));
        return new() {
            Name = JStr(m, "name"), Type = NonEmptyOr(JStr(m, "type"), "select"),
            Members = JStrList(m, "proxies") ?? [], Providers = JStrList(m, "use"), Default = N("default"), Url = N("url"),
            Interval = AppConstants.ParseDurationSeconds(JStr(m, "interval")), Timeout = JInt(m, "timeout"),
            Tolerance = JInt(m, "tolerance"), Lazy = JBool(m, "lazy"), DisableUdp = JBool(m, "disable-udp"),
            IncludeAll = JBool(m, "include-all"), IncludeAllProxies = JBool(m, "include-all-proxies"),
            IncludeAllProviders = JBool(m, "include-all-providers"), Hidden = JBool(m, "hidden"), Filter = N("filter"),
            ExcludeFilter = N("exclude-filter"), ExcludeType = N("exclude-type"), ExpectedStatus = N("expected-status"),
            EmptyFallback = N("empty-fallback"), Icon = N("icon"), MaxFailedTimes = JInt(m, "max-failed-times"),
            Strategy = N("strategy")
        };
    }

    private static List<PolicyGroup> ParseRawPolicyGroups(JsonElement root) {
        if (!root.TryGetProperty("proxy-groups", out var seq) || seq.ValueKind != JsonValueKind.Array) return [];
        var list = new List<PolicyGroup>(seq.GetArrayLength());
        foreach (var m in seq.EnumerateArray()) {
            if (m.ValueKind != JsonValueKind.Object) continue;
            list.Add(ParsePolicyGroupFromElement(m));
        }
        return list;
    }

    internal static RuleProviderDef ParseRuleProviderFromElement(JsonElement el, RuleProviderDef? existing = null) {
        var baseDef = existing?.Clone() ?? new RuleProviderDef();
        if (el.TryGetProperty("type", out var tEl) && ScalarStr(tEl) is { Length: > 0 } t) baseDef.Type = t.Trim();
        if (el.TryGetProperty("behavior", out var bEl) && ScalarStr(bEl) is { Length: > 0 } b) baseDef.Behavior = b.Trim();
        if (el.TryGetProperty("url", out var uEl) && ScalarStr(uEl) is { } u) baseDef.Url = u.Trim();
        if (el.TryGetProperty("format", out var fEl) && ScalarStr(fEl) is { Length: > 0 } f) baseDef.Format = f.Trim();
        if (el.TryGetProperty("interval", out var ivEl) && ElInt(ivEl) is > 0 and var iv) baseDef.Interval = iv;
        if (el.TryGetProperty("path", out var pEl) && ScalarStr(pEl) is { } p)
            baseDef.Path = ProxyProviderValidator.SafeProviderPath(p);
        if (el.TryGetProperty("proxy", out var prEl) && ScalarStr(prEl) is { } prRaw) {
            var rp = prRaw.Trim() is { Length: <= 256 } x && x.IndexOfAny(['\r', '\n', ',']) < 0 ? x : "";
            baseDef.Proxy = NullIfEmpty(rp);
        }
        return baseDef;
    }

    private static Dictionary<string, RuleProviderDef> ParseRuleProviders(JsonElement root) {
        var dict = new Dictionary<string, RuleProviderDef>(SC.Ordinal);
        if (JObj(root, "rule-providers") is not { } rpMap) return dict;
        foreach (var p in rpMap.EnumerateObject()) {
            if (string.IsNullOrWhiteSpace(p.Name) || p.Value.ValueKind != JsonValueKind.Object) continue;
            dict[p.Name.Trim()] = ParseRuleProviderFromElement(p.Value);
        }
        return dict;
    }

    private static Dictionary<string, Dictionary<string, JsonElement>> ParseProxyProviders(JsonElement root) {
        Dictionary<string, Dictionary<string, JsonElement>> dict = new(SC.Ordinal);
        if (JObj(root, "proxy-providers") is not { } m) return dict;
        foreach (var p in m.EnumerateObject())
            if (!string.IsNullOrWhiteSpace(p.Name) && p.Value.ValueKind == JsonValueKind.Object) dict[p.Name.Trim()] = ToDict(p.Value);
        return dict;
    }

    private static Dictionary<string, List<string>> ParseStringListMap(JsonElement parent, string key, int maxEntries, int maxItems) {
        var dict = new Dictionary<string, List<string>>(SC.Ordinal);
        if (JObj(parent, key) is not { } sub) return dict;
        foreach (var p in sub.EnumerateObject())
            if (dict.Count < maxEntries && !string.IsNullOrWhiteSpace(p.Name) && p.Name.Trim() is { Length: <= 512 } k
                && k.IndexOfAny(['\r', '\n']) < 0 && ExtractCleanList(p.Value, maxItems) is { Count: > 0 } v)
                dict[k] = v;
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

    private const int MaxJsonNodes = 2_000_000;

    private static JsonDocument YamlSubsetToJsonDoc(YamlMappingNode map, Func<string, bool>? filter, int depth = 0) {
        using var buf = new PooledBufferWriter<byte>(4096);
        var budget = MaxJsonNodes;
        using (var w = new Utf8JsonWriter(buf)) WriteYamlMap(w, map, depth, false, ref budget, filter);
        return JsonDocument.Parse(buf.WrittenSpan.ToArray());
    }

    private static void WriteYamlMap(
        Utf8JsonWriter w, YamlMappingNode map, int depth, bool forceStr, ref int budget, Func<string, bool>? filter = null) {
        if (--budget < 0) throw new InvalidDataException("YAML document exceeds maximum expanded node budget.");
        w.WriteStartObject();
        foreach (var (kn, vn) in map.Children)
            if (kn is YamlScalarNode k && !string.IsNullOrEmpty(k.Value)
                && k.Value is not ("__proto__" or "prototype" or "constructor") && (filter == null || filter(k.Value))) {
                w.WritePropertyName(k.Value);
                WriteYamlToJson(w, vn, depth + 1, ref budget, k.Value, forceStr);
            }
        w.WriteEndObject();
    }

    private static void WriteYamlToJson(Utf8JsonWriter w, YamlNode node, int depth, ref int budget, string? prop = null, bool forceStr = false) {
        if (--budget < 0) throw new InvalidDataException("YAML document exceeds maximum expanded node budget.");
        if (depth > 24) { w.WriteNullValue(); return; }
        switch (node) {
            case YamlScalarNode s:
                if (s.Value is null) w.WriteNullValue(); else WriteScalarSpan(w, s.Value.AsSpan(), s.Style, prop.AsSpan(), forceStr);
                break;
            case YamlSequenceNode seq:
                w.WriteStartArray();
                int max = depth <= 1 ? 500_000 : 100_000, n = 0;
                foreach (var c in seq.Children) { if (n++ >= max) break; WriteYamlToJson(w, c, depth + 1, ref budget, forceStr: forceStr); }
                w.WriteEndArray();
                break;
            case YamlMappingNode map: WriteYamlMap(w, map, depth, forceStr || string.Equals(prop, "headers", Ci), ref budget); break;
            default: w.WriteNullValue(); break;
        }
    }

    internal static void WriteScalarSpan(
        Utf8JsonWriter w, ReadOnlySpan<char> v, ScalarStyle style, ReadOnlySpan<char> prop = default, bool forceStr = false) {
        if (style is ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted or ScalarStyle.Literal or ScalarStyle.Folded
            || forceStr || (!prop.IsEmpty && AlwaysStringLookup.Contains(prop))) {
            w.WriteStringValue(v); return;
        }
        if (v.IsEmpty || v.SequenceEqual("null") || v.SequenceEqual("~")) { w.WriteNullValue(); return; }
        if (v.Equals("true", Ci) || v.Equals("false", Ci)) { w.WriteBooleanValue(v.Equals("true", Ci)); return; }
        var ok = !(v.Length > 1 && v[0] == '0' && v[1] != '.');
        if (ok && long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) { w.WriteNumberValue(l); return; }
        if (ok && v.IndexOf('.') >= 0 && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            && double.IsFinite(d)) { w.WriteNumberValue(d); return; }
        w.WriteStringValue(v);
    }

    private static Dictionary<string, JsonElement> ToDict(JsonElement obj) {
        var d = new Dictionary<string, JsonElement>(12, SC.Ordinal);
        foreach (var p in obj.EnumerateObject()) d[p.Name] = p.Value;
        return d;
    }

    internal static string StripIpv6Brackets(string h) =>
        h.Length >= 4 && h[0] == '[' && h[^1] == ']' && IPAddress.TryParse(h[1..^1], out _) ? h[1..^1] : h;
    internal static string? ScalarStr(JsonElement el) => el.ValueKind switch {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null
    };
    internal static string JStr(JsonElement o, string k) => o.TryGetProperty(k, out var el) ? ScalarStr(el) ?? "" : "";
    private static JsonElement? JObj(JsonElement o, string k) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.Object ? el : null;
    private static int? ElInt(JsonElement el) => el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n) ? n
        : el.ValueKind == JsonValueKind.String && int.TryParse(
            el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : null;
    private static bool? ElBool(JsonElement el) => el.ValueKind == JsonValueKind.True ? true
        : el.ValueKind == JsonValueKind.False ? false
        : el.ValueKind == JsonValueKind.String && el.GetString() is { } s
            ? (s.Equals("true", Ci) ? true : s.Equals("false", Ci) ? false : null) : null;
    private static List<string>? ElStrList(JsonElement el) {
        if (el.ValueKind != JsonValueKind.Array)
            return ScalarStr(el)?.Trim() is { Length: > 0 } single ? [single] : null;
        var list = new List<string>(el.GetArrayLength());
        foreach (var x in el.EnumerateArray()) if (ScalarStr(x)?.Trim() is { Length: > 0 } s) list.Add(s);
        return list.Count > 0 ? list : null;
    }
    internal static int? JInt(JsonElement o, string k) => o.TryGetProperty(k, out var el) ? ElInt(el) : null;
    private static bool? JBool(JsonElement o, string k) => o.TryGetProperty(k, out var el) ? ElBool(el) : null;
    private static List<string>? JStrList(JsonElement o, string k) => o.TryGetProperty(k, out var el) ? ElStrList(el) : null;
    private static List<string> ExtractCleanList(JsonElement el, int maxItems) {
        static string? Clean(JsonElement x) =>
            ScalarStr(x)?.Trim() is { Length: > 0 and <= 1024 } s && s.IndexOfAny(['\r', '\n']) < 0 ? s : null;
        if (el.ValueKind != JsonValueKind.Array) return Clean(el) is { } single ? [single] : [];
        var list = new List<string>(Math.Min(maxItems, el.GetArrayLength()));
        foreach (var x in el.EnumerateArray()) {
            if (list.Count >= maxItems) break;
            if (Clean(x) is { } s) list.Add(s);
        }
        return list;
    }
    internal static string NonEmptyOr(string? a, string fb) => !string.IsNullOrWhiteSpace(a) ? a : fb;
    internal static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
