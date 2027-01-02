using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;
using SC = System.StringComparer;

namespace Dart.Core.Serialization;

/// <summary>
/// Canonical SHA-256 fingerprinting helpers for proxy nodes and subscription payloads,
/// hosted in the Serialization layer so both Converter and Storage can share them acyclically.
/// </summary>
public static class ModelFingerprints {
    private const int HashChunkSize = 8192;

    public static string NodeFingerprint(ProxyNode node) {
        using var writer = new CanonicalHashWriter();
        if (node is null) writer.WriteNull();
        else writer.WriteProxyNode(node, skipName: true);
        return writer.FinishHex();
    }

    public static string ConfigFingerprint(HydratedSubscription sub) {
        ArgumentNullException.ThrowIfNull(sub);
        using var writer = new CanonicalHashWriter();
        writer.WriteSubscriptionPayload(
            sub.Nodes,
            sub.PolicyGroups,
            sub.ClashRules,
            sub.ClashRuleProviders,
            sub.ClashProxyProviders,
            sub.ClashHosts,
            sub.ClashDns,
            dnsChecked: false,
            dnsSchemaVersion: 0);
        return writer.FinishHex();
    }

    public static string ConfigPayloadFingerprint(SubscriptionPayload payload) {
        ArgumentNullException.ThrowIfNull(payload);
        using var writer = new CanonicalHashWriter();
        writer.WriteSubscriptionPayload(
            payload.Nodes,
            payload.PolicyGroups,
            payload.ClashRules,
            payload.ClashRuleProviders,
            payload.ClashProxyProviders,
            payload.ClashHosts,
            payload.ClashDns,
            dnsChecked: false,
            dnsSchemaVersion: 0);
        return writer.FinishHex();
    }

    public static ProfileUpdateSummary ComputeUpdateSummary(HydratedSubscription current, HydratedSubscription next) {
        var ph = !string.IsNullOrEmpty(current.ConfigHash) ? current.ConfigHash : ConfigFingerprint(current);
        var ch = !string.IsNullOrEmpty(next.ConfigHash) ? next.ConfigHash : ConfigFingerprint(next);
        HashSet<string> before = new(current.Nodes.Select(static n => n.Name), SC.Ordinal);
        HashSet<string> after = new(next.Nodes.Count, SC.Ordinal);
        var added = 0;
        foreach (var n in next.Nodes) {
            if (after.Add(n.Name) && !before.Contains(n.Name)) added++;
        }
        return new() {
            Changed = !string.Equals(ph, ch, StringComparison.Ordinal),
            NodesAfter = next.Nodes.Count,
            NodesAdded = added,
            NodesRemoved = before.Count(n => !after.Contains(n)),
        };
    }

    public static void AppendCanonicalJson(StringBuilder sb, JsonElement el) {
        switch (el.ValueKind) {
            case JsonValueKind.String:
                sb.Append(JsonSerializer.Serialize(el.GetString() ?? "", DartJsonContext.Compact.String));
                break;
            case JsonValueKind.Number: sb.Append(el.GetRawText()); break;
            case JsonValueKind.True: sb.Append("true"); break;
            case JsonValueKind.False: sb.Append("false"); break;
            case JsonValueKind.Array:
                sb.Append('[');
                var first = true;
                foreach (var x in el.EnumerateArray()) {
                    if (!first) sb.Append(',');
                    first = false;
                    AppendCanonicalJson(sb, x);
                }
                sb.Append(']');
                break;
            case JsonValueKind.Object:
                sb.Append('{');
                Dictionary<string, JsonElement> dedup = new(SC.OrdinalIgnoreCase);
                foreach (var p in el.EnumerateObject()) dedup[p.Name] = p.Value;
                var keys = dedup.Keys.OrderBy(static k => k, SC.OrdinalIgnoreCase).ToList();
                for (var i = 0; i < keys.Count; i++) {
                    if (i > 0) sb.Append(',');
                    sb.Append(keys[i].ToLowerInvariant()).Append(':');
                    AppendCanonicalJson(sb, dedup[keys[i]]);
                }
                sb.Append('}');
                break;
            default: sb.Append("null"); break;
        }
    }

    private sealed class KeyValuePairOrdinalComparer<TValue> : IComparer<KeyValuePair<string, TValue>> {
        public static readonly KeyValuePairOrdinalComparer<TValue> Instance = new();
        public int Compare(KeyValuePair<string, TValue> x, KeyValuePair<string, TValue> y) =>
            string.CompareOrdinal(x.Key, y.Key);
    }

    private sealed class JsonPropertyOrdinalComparer : IComparer<JsonProperty> {
        public static readonly JsonPropertyOrdinalComparer Instance = new();
        public int Compare(JsonProperty x, JsonProperty y) =>
            string.CompareOrdinal(x.Name, y.Name);
    }

    private ref struct CanonicalHashWriter : IDisposable {
        private IncrementalHash _hash;
        private byte[] _buf;
        private int _pos;

        public CanonicalHashWriter() {
            _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            _buf = ArrayPool<byte>.Shared.Rent(HashChunkSize);
            _pos = 0;
        }

        public void Dispose() {
            var hash = _hash;
            _hash = null!;
            hash?.Dispose();

            var buf = _buf;
            _buf = null!;
            if (buf is not null) ArrayPool<byte>.Shared.Return(buf);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Flush() {
            if (_pos > 0) {
                _hash.AppendData(_buf, 0, _pos);
                _pos = 0;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EnsureSpace(int needed) {
            if (_buf.Length - _pos < needed) Flush();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteByte(byte b) {
            if (_pos >= _buf.Length) Flush();
            _buf[_pos++] = b;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteBytes(ReadOnlySpan<byte> data) {
            if (data.Length <= _buf.Length - _pos) {
                data.CopyTo(_buf.AsSpan(_pos));
                _pos += data.Length;
                return;
            }
            Flush();
            if (data.Length >= _buf.Length) {
                _hash.AppendData(data);
            } else {
                data.CopyTo(_buf);
                _pos = data.Length;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WritePrefixed(byte pre, int val, byte sfx) {
            EnsureSpace(16);
            _buf[_pos] = pre;
            Utf8Formatter.TryFormat(val, _buf.AsSpan(_pos + 1), out var w);
            _buf[_pos + 1 + w] = sfx;
            _pos += w + 2;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteAsciiKey(ReadOnlySpan<byte> asciiKey) {
            WritePrefixed((byte)'s', asciiKey.Length, (byte)':');
            WriteBytes(asciiKey);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteNull() => WriteBytes("null;"u8);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteBool(bool val) => WriteBytes(val ? "b1;"u8 : "b0;"u8);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteInt(int val) {
            EnsureSpace(16);
            _buf[_pos] = (byte)'n';
            Utf8Formatter.TryFormat(val, _buf.AsSpan(_pos + 1), out var w);
            _buf[_pos + 1 + w] = (byte)';';
            _pos += w + 2;
        }

        private void WriteDouble(double d) {
            EnsureSpace(48);
            if (!d.TryFormat(_buf.AsSpan(_pos + 1), out var n, "G17", CultureInfo.InvariantCulture)) {
                WriteBytes("nnull;"u8);
                return;
            }
            _buf[_pos] = (byte)'n';
            _buf[_pos + 1 + n] = (byte)';';
            _pos += n + 2;
        }

        private void WriteString(string s) {
            var len = Encoding.UTF8.GetByteCount(s);
            WritePrefixed((byte)'s', len, (byte)':');
            if (len == 0) return;

            if (len <= _buf.Length) {
                EnsureSpace(len);
                Encoding.UTF8.GetBytes(s, _buf.AsSpan(_pos));
                _pos += len;
                return;
            }

            Flush();
            var encoder = Encoding.UTF8.GetEncoder();
            var chars = s.AsSpan();
            var charOffset = 0;
            while (charOffset < chars.Length) {
                encoder.Convert(chars[charOffset..], _buf, flush: true, out var charsUsed, out var bytesUsed, out var completed);
                if (bytesUsed > 0) _hash.AppendData(_buf, 0, bytesUsed);
                charOffset += charsUsed;
                if (completed && charOffset >= chars.Length) break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteNullableString(string? s) {
            if (s is null) WriteNull();
            else WriteString(s);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WritePropString(ReadOnlySpan<byte> key, string value) {
            WriteAsciiKey(key);
            WriteString(value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WritePropInt(ReadOnlySpan<byte> key, int value) {
            WriteAsciiKey(key);
            WriteInt(value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WritePropBool(ReadOnlySpan<byte> key, bool value) {
            WriteAsciiKey(key);
            WriteBool(value);
        }

        private void WriteStringList(List<string>? list) {
            if (list is null || list.Count == 0) {
                WriteBytes("a0[]"u8);
                return;
            }
            WritePrefixed((byte)'a', list.Count, (byte)'[');
            for (var i = 0; i < list.Count; i++) WriteNullableString(list[i]);
            WriteByte((byte)']');
        }

        private void WriteStringDict(Dictionary<string, string>? dict) {
            if (dict is null || dict.Count == 0) {
                WriteBytes("o0{}"u8);
                return;
            }
            if (dict.Count == 1) {
                foreach (var kv in dict) {
                    WriteBytes("o1{"u8);
                    WriteString(kv.Key);
                    WriteNullableString(kv.Value);
                    WriteByte((byte)'}');
                }
                return;
            }
            var entries = ArrayPool<KeyValuePair<string, string>>.Shared.Rent(dict.Count);
            try {
                var count = 0;
                foreach (var kv in dict) entries[count++] = kv;
                Array.Sort(entries, 0, count, KeyValuePairOrdinalComparer<string>.Instance);
                WritePrefixed((byte)'o', count, (byte)'{');
                for (var i = 0; i < count; i++) {
                    WriteString(entries[i].Key);
                    WriteNullableString(entries[i].Value);
                }
                WriteByte((byte)'}');
            } finally {
                ArrayPool<KeyValuePair<string, string>>.Shared.Return(entries, clearArray: true);
            }
        }

        private void WriteStringListDict(Dictionary<string, List<string>>? dict) {
            if (dict is null || dict.Count == 0) {
                WriteBytes("o0{}"u8);
                return;
            }
            if (dict.Count == 1) {
                foreach (var kv in dict) {
                    WriteBytes("o1{"u8);
                    WriteString(kv.Key);
                    if (kv.Value is null) WriteNull();
                    else WriteStringList(kv.Value);
                    WriteByte((byte)'}');
                }
                return;
            }
            var entries = ArrayPool<KeyValuePair<string, List<string>>>.Shared.Rent(dict.Count);
            try {
                var count = 0;
                foreach (var kv in dict) entries[count++] = kv;
                Array.Sort(entries, 0, count, KeyValuePairOrdinalComparer<List<string>>.Instance);
                WritePrefixed((byte)'o', count, (byte)'{');
                for (var i = 0; i < count; i++) {
                    WriteString(entries[i].Key);
                    var val = entries[i].Value;
                    if (val is null) WriteNull();
                    else WriteStringList(val);
                }
                WriteByte((byte)'}');
            } finally {
                ArrayPool<KeyValuePair<string, List<string>>>.Shared.Return(entries, clearArray: true);
            }
        }

        private void WriteRuleProviderDict(Dictionary<string, RuleProviderDef>? dict) {
            if (dict is null || dict.Count == 0) {
                WriteBytes("o0{}"u8);
                return;
            }
            if (dict.Count == 1) {
                foreach (var kv in dict) {
                    WriteBytes("o1{"u8);
                    WriteString(kv.Key);
                    if (kv.Value is null) WriteNull();
                    else WriteRuleProviderDef(kv.Value);
                    WriteByte((byte)'}');
                }
                return;
            }
            var entries = ArrayPool<KeyValuePair<string, RuleProviderDef>>.Shared.Rent(dict.Count);
            try {
                var count = 0;
                foreach (var kv in dict) entries[count++] = kv;
                Array.Sort(entries, 0, count, KeyValuePairOrdinalComparer<RuleProviderDef>.Instance);
                WritePrefixed((byte)'o', count, (byte)'{');
                for (var i = 0; i < count; i++) {
                    WriteString(entries[i].Key);
                    var val = entries[i].Value;
                    if (val is null) WriteNull();
                    else WriteRuleProviderDef(val);
                }
                WriteByte((byte)'}');
            } finally {
                ArrayPool<KeyValuePair<string, RuleProviderDef>>.Shared.Return(entries, clearArray: true);
            }
        }

        private void WriteProxyProviderDict(Dictionary<string, Dictionary<string, JsonElement>>? dict) {
            if (dict is null || dict.Count == 0) {
                WriteBytes("o0{}"u8);
                return;
            }
            if (dict.Count == 1) {
                foreach (var kv in dict) {
                    WriteBytes("o1{"u8);
                    WriteString(kv.Key);
                    if (kv.Value is null) WriteNull();
                    else WriteJsonElementDict(kv.Value, skip: null);
                    WriteByte((byte)'}');
                }
                return;
            }
            var entries = ArrayPool<KeyValuePair<string, Dictionary<string, JsonElement>>>.Shared.Rent(dict.Count);
            try {
                var count = 0;
                foreach (var kv in dict) entries[count++] = kv;
                Array.Sort(entries, 0, count, KeyValuePairOrdinalComparer<Dictionary<string, JsonElement>>.Instance);
                WritePrefixed((byte)'o', count, (byte)'{');
                for (var i = 0; i < count; i++) {
                    WriteString(entries[i].Key);
                    var val = entries[i].Value;
                    if (val is null) WriteNull();
                    else WriteJsonElementDict(val, skip: null);
                }
                WriteByte((byte)'}');
            } finally {
                ArrayPool<KeyValuePair<string, Dictionary<string, JsonElement>>>.Shared.Return(entries, clearArray: true);
            }
        }

        private void WriteJsonElementDict(Dictionary<string, JsonElement>? dict, string? skip) {
            if (dict is null || dict.Count == 0) {
                WriteBytes("o0{}"u8);
                return;
            }
            if (dict.Count == 1) {
                foreach (var kv in dict) {
                    if (kv.Value.ValueKind == JsonValueKind.Undefined
                        || (skip is not null && string.Equals(kv.Key, skip, StringComparison.Ordinal))) {
                        WriteBytes("o0{}"u8);
                        return;
                    }
                    WriteBytes("o1{"u8);
                    WriteString(kv.Key);
                    WriteJsonElement(kv.Value, skip is not null && kv.Key is "rawProxy" or "mihomoProxy" ? skip : null);
                    WriteByte((byte)'}');
                }
                return;
            }
            var entries = ArrayPool<KeyValuePair<string, JsonElement>>.Shared.Rent(dict.Count);
            try {
                var count = 0;
                foreach (var kv in dict) {
                    if (kv.Value.ValueKind != JsonValueKind.Undefined
                        && (skip is null || !string.Equals(kv.Key, skip, StringComparison.Ordinal))) {
                        entries[count++] = kv;
                    }
                }
                if (count == 0) {
                    WriteBytes("o0{}"u8);
                    return;
                }
                if (count > 1) Array.Sort(entries, 0, count, KeyValuePairOrdinalComparer<JsonElement>.Instance);
                WritePrefixed((byte)'o', count, (byte)'{');
                for (var i = 0; i < count; i++) {
                    var key = entries[i].Key;
                    WriteString(key);
                    WriteJsonElement(entries[i].Value, skip is not null && key is "rawProxy" or "mihomoProxy" ? skip : null);
                }
                WriteByte((byte)'}');
            } finally {
                ArrayPool<KeyValuePair<string, JsonElement>>.Shared.Return(entries, clearArray: true);
            }
        }

        private void WriteJsonElement(JsonElement el, string? skip) {
            switch (el.ValueKind) {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    WriteNull();
                    break;
                case JsonValueKind.True:
                    WriteBool(true);
                    break;
                case JsonValueKind.False:
                    WriteBool(false);
                    break;
                case JsonValueKind.Number:
                    if (el.TryGetDouble(out var d) && double.IsFinite(d)) WriteDouble(d);
                    else WriteBytes("nnull;"u8);
                    break;
                case JsonValueKind.String:
                    WriteString(el.GetString() ?? "");
                    break;
                case JsonValueKind.Array:
                    WritePrefixed((byte)'a', el.GetArrayLength(), (byte)'[');
                    foreach (var x in el.EnumerateArray()) WriteJsonElement(x, null);
                    WriteByte((byte)']');
                    break;
                case JsonValueKind.Object: {
                        JsonProperty[]? props = null;
                        var count = 0;
                        try {
                            foreach (var p in el.EnumerateObject()) {
                                if (p.Value.ValueKind == JsonValueKind.Undefined
                                    || (skip is not null && string.Equals(p.Name, skip, StringComparison.Ordinal))) {
                                    continue;
                                }
                                if (props is null) {
                                    props = ArrayPool<JsonProperty>.Shared.Rent(16);
                                } else if (count == props.Length) {
                                    var bigger = ArrayPool<JsonProperty>.Shared.Rent(props.Length * 2);
                                    Array.Copy(props, bigger, count);
                                    ArrayPool<JsonProperty>.Shared.Return(props, clearArray: true);
                                    props = bigger;
                                }
                                props[count++] = p;
                            }
                            if (count == 0) {
                                WriteBytes("o0{}"u8);
                                return;
                            }
                            if (count > 1) Array.Sort(props!, 0, count, JsonPropertyOrdinalComparer.Instance);
                            WritePrefixed((byte)'o', count, (byte)'{');
                            for (var i = 0; i < count; i++) {
                                var name = props![i].Name;
                                WriteString(name);
                                WriteJsonElement(props[i].Value, skip is not null && name is "rawProxy" or "mihomoProxy" ? skip : null);
                            }
                            WriteByte((byte)'}');
                        } finally {
                            if (props is not null) ArrayPool<JsonProperty>.Shared.Return(props, clearArray: true);
                        }
                        break;
                    }
            }
        }

        private void WriteRealityOptions(RealityOptions opt) {
            var count = 0;
            if (opt.PublicKey is not null) count++;
            if (opt.ShortId is not null) count++;
            WritePrefixed((byte)'o', count, (byte)'{');
            if (opt.PublicKey is not null) WritePropString("publicKey"u8, opt.PublicKey);
            if (opt.ShortId is not null) WritePropString("shortId"u8, opt.ShortId);
            WriteByte((byte)'}');
        }

        private void WriteWsOptions(WsOptions opt) {
            var count = 0;
            if (opt.Headers is not null) count++;
            if (opt.Path is not null) count++;
            WritePrefixed((byte)'o', count, (byte)'{');
            if (opt.Headers is not null) { WriteAsciiKey("headers"u8); WriteStringDict(opt.Headers); }
            if (opt.Path is not null) WritePropString("path"u8, opt.Path);
            WriteByte((byte)'}');
        }

        private void WriteGrpcOptions(GrpcOptions opt) {
            if (opt.ServiceName is null) {
                WriteBytes("o0{}"u8);
                return;
            }
            WriteBytes("o1{"u8);
            WritePropString("serviceName"u8, opt.ServiceName);
            WriteByte((byte)'}');
        }

        private void WriteH2Options(H2Options opt) {
            var count = 0;
            if (opt.Host is not null) count++;
            if (opt.Path is not null) count++;
            WritePrefixed((byte)'o', count, (byte)'{');
            if (opt.Host is not null) { WriteAsciiKey("host"u8); WriteStringList(opt.Host); }
            if (opt.Path is not null) WritePropString("path"u8, opt.Path);
            WriteByte((byte)'}');
        }

        private void WriteRuleProviderDef(RuleProviderDef def) {
            var count = 0;
            if (def.Behavior is not null) count++;
            if (def.Format is not null) count++;
            if (def.Interval.HasValue) count++;
            if (def.Path is not null) count++;
            if (def.Proxy is not null) count++;
            if (def.Type is not null) count++;
            if (def.Url is not null) count++;

            WritePrefixed((byte)'o', count, (byte)'{');
            if (def.Behavior is not null) WritePropString("behavior"u8, def.Behavior);
            if (def.Format is not null) WritePropString("format"u8, def.Format);
            if (def.Interval.HasValue) WritePropInt("interval"u8, def.Interval.Value);
            if (def.Path is not null) WritePropString("path"u8, def.Path);
            if (def.Proxy is not null) WritePropString("proxy"u8, def.Proxy);
            if (def.Type is not null) WritePropString("type"u8, def.Type);
            if (def.Url is not null) WritePropString("url"u8, def.Url);
            WriteByte((byte)'}');
        }

        private void WriteProfileDnsConfig(ProfileDnsConfig dns) {
            var count = 0;
            if (dns.DefaultNameserver is not null) count++;
            if (dns.DirectNameserver is not null) count++;
            if (dns.FakeIpFilter is not null) count++;
            if (dns.Fallback is not null) count++;
            if (dns.Listen is not null) count++;
            if (dns.Nameserver is not null) count++;
            if (dns.NameserverPolicy is not null) count++;
            if (dns.ProxyServerNameserver is not null) count++;
            if (dns.ProxyServerNameserverPolicy is not null) count++;

            WritePrefixed((byte)'o', count, (byte)'{');
            if (dns.DefaultNameserver is not null) { WriteAsciiKey("defaultNameserver"u8); WriteStringList(dns.DefaultNameserver); }
            if (dns.DirectNameserver is not null) { WriteAsciiKey("directNameserver"u8); WriteStringList(dns.DirectNameserver); }
            if (dns.FakeIpFilter is not null) { WriteAsciiKey("fakeIpFilter"u8); WriteStringList(dns.FakeIpFilter); }
            if (dns.Fallback is not null) { WriteAsciiKey("fallback"u8); WriteStringList(dns.Fallback); }
            if (dns.Listen is not null) WritePropString("listen"u8, dns.Listen);
            if (dns.Nameserver is not null) { WriteAsciiKey("nameserver"u8); WriteStringList(dns.Nameserver); }
            if (dns.NameserverPolicy is not null) { WriteAsciiKey("nameserverPolicy"u8); WriteStringListDict(dns.NameserverPolicy); }
            if (dns.ProxyServerNameserver is not null) { WriteAsciiKey("proxyServerNameserver"u8); WriteStringList(dns.ProxyServerNameserver); }
            if (dns.ProxyServerNameserverPolicy is not null) { WriteAsciiKey("proxyServerNameserverPolicy"u8); WriteStringListDict(dns.ProxyServerNameserverPolicy); }
            WriteByte((byte)'}');
        }

        private void WritePolicyGroup(PolicyGroup g) {
            var count = 0;
            if (g.Default is not null) count++;
            if (g.DisableUdp.HasValue) count++;
            if (g.EmptyFallback is not null) count++;
            if (g.ExcludeFilter is not null) count++;
            if (g.ExcludeType is not null) count++;
            if (g.ExpectedStatus is not null) count++;
            if (g.Filter is not null) count++;
            if (g.Hidden.HasValue) count++;
            if (g.Icon is not null) count++;
            if (g.IncludeAll.HasValue) count++;
            if (g.IncludeAllProviders.HasValue) count++;
            if (g.IncludeAllProxies.HasValue) count++;
            if (g.Interval.HasValue) count++;
            if (g.Lazy.HasValue) count++;
            if (g.MaxFailedTimes.HasValue) count++;
            if (g.Members is not null) count++;
            if (g.Name is not null) count++;
            if (g.Providers is not null) count++;
            if (g.Strategy is not null) count++;
            if (g.Timeout.HasValue) count++;
            if (g.Tolerance.HasValue) count++;
            if (g.Type is not null) count++;
            if (g.Url is not null) count++;

            WritePrefixed((byte)'o', count, (byte)'{');
            if (g.Default is not null) WritePropString("default"u8, g.Default);
            if (g.DisableUdp.HasValue) WritePropBool("disableUdp"u8, g.DisableUdp.Value);
            if (g.EmptyFallback is not null) WritePropString("emptyFallback"u8, g.EmptyFallback);
            if (g.ExcludeFilter is not null) WritePropString("excludeFilter"u8, g.ExcludeFilter);
            if (g.ExcludeType is not null) WritePropString("excludeType"u8, g.ExcludeType);
            if (g.ExpectedStatus is not null) WritePropString("expectedStatus"u8, g.ExpectedStatus);
            if (g.Filter is not null) WritePropString("filter"u8, g.Filter);
            if (g.Hidden.HasValue) WritePropBool("hidden"u8, g.Hidden.Value);
            if (g.Icon is not null) WritePropString("icon"u8, g.Icon);
            if (g.IncludeAll.HasValue) WritePropBool("includeAll"u8, g.IncludeAll.Value);
            if (g.IncludeAllProviders.HasValue) WritePropBool("includeAllProviders"u8, g.IncludeAllProviders.Value);
            if (g.IncludeAllProxies.HasValue) WritePropBool("includeAllProxies"u8, g.IncludeAllProxies.Value);
            if (g.Interval.HasValue) WritePropInt("interval"u8, g.Interval.Value);
            if (g.Lazy.HasValue) WritePropBool("lazy"u8, g.Lazy.Value);
            if (g.MaxFailedTimes.HasValue) WritePropInt("maxFailedTimes"u8, g.MaxFailedTimes.Value);
            if (g.Members is not null) { WriteAsciiKey("members"u8); WriteStringList(g.Members); }
            if (g.Name is not null) WritePropString("name"u8, g.Name);
            if (g.Providers is not null) { WriteAsciiKey("providers"u8); WriteStringList(g.Providers); }
            if (g.Strategy is not null) WritePropString("strategy"u8, g.Strategy);
            if (g.Timeout.HasValue) WritePropInt("timeout"u8, g.Timeout.Value);
            if (g.Tolerance.HasValue) WritePropInt("tolerance"u8, g.Tolerance.Value);
            if (g.Type is not null) WritePropString("type"u8, g.Type);
            if (g.Url is not null) WritePropString("url"u8, g.Url);
            WriteByte((byte)'}');
        }

        public void WriteProxyNode(ProxyNode n, bool skipName) {
            var count = 1; // Port (int) is always emitted
            if (n.Alpn is not null) count++;
            if (n.AlterId.HasValue) count++;
            if (n.AuthStr is not null) count++;
            if (n.Cipher is not null) count++;
            if (n.ClientFingerprint is not null) count++;
            if (n.CongestionControl is not null) count++;
            if (n.DialerProxy is not null) count++;
            if (n.Down is not null) count++;
            if (n.Flow is not null) count++;
            if (n.GrpcOpts is not null) count++;
            if (n.H2Opts is not null) count++;
            if (n.IdleCheck is not null) count++;
            if (n.IdleTimeout is not null) count++;
            if (n.MinIdleSession.HasValue) count++;
            if (!skipName && n.Name is not null) count++;
            if (n.Network is not null) count++;
            if (n.Obfs is not null) count++;
            if (n.ObfsPassword is not null) count++;
            if (n.PacketEncoding is not null) count++;
            if (n.Password is not null) count++;
            if (n.Plugin is not null) count++;
            if (n.PluginOpts is not null) count++;
            if (n.PortHopInterval.HasValue) count++;
            if (n.ProviderName is not null) count++;
            if (n.RawProxy is not null) count++;
            if (n.Reality is not null) count++;
            if (n.Server is not null) count++;
            if (n.Servername is not null) count++;
            if (n.SkipCertVerify.HasValue) count++;
            if (n.Tls.HasValue) count++;
            if (n.Type is not null) count++;
            if (n.Udp.HasValue) count++;
            if (n.UdpRelayMode is not null) count++;
            if (n.Up is not null) count++;
            if (n.Username is not null) count++;
            if (n.Uuid is not null) count++;
            if (n.WsOpts is not null) count++;

            WritePrefixed((byte)'o', count, (byte)'{');
            if (n.Alpn is not null) { WriteAsciiKey("alpn"u8); WriteStringList(n.Alpn); }
            if (n.AlterId.HasValue) WritePropInt("alterId"u8, n.AlterId.Value);
            if (n.AuthStr is not null) WritePropString("authStr"u8, n.AuthStr);
            if (n.Cipher is not null) WritePropString("cipher"u8, n.Cipher);
            if (n.ClientFingerprint is not null) WritePropString("clientFingerprint"u8, n.ClientFingerprint);
            if (n.CongestionControl is not null) WritePropString("congestionControl"u8, n.CongestionControl);
            if (n.DialerProxy is not null) WritePropString("dialerProxy"u8, n.DialerProxy);
            if (n.Down is not null) WritePropString("down"u8, n.Down);
            if (n.Flow is not null) WritePropString("flow"u8, n.Flow);
            if (n.GrpcOpts is not null) { WriteAsciiKey("grpcOpts"u8); WriteGrpcOptions(n.GrpcOpts); }
            if (n.H2Opts is not null) { WriteAsciiKey("h2Opts"u8); WriteH2Options(n.H2Opts); }
            if (n.IdleCheck is not null) WritePropString("idleCheck"u8, n.IdleCheck);
            if (n.IdleTimeout is not null) WritePropString("idleTimeout"u8, n.IdleTimeout);
            if (n.MinIdleSession.HasValue) WritePropInt("minIdleSession"u8, n.MinIdleSession.Value);
            if (!skipName && n.Name is not null) WritePropString("name"u8, n.Name);
            if (n.Network is not null) WritePropString("network"u8, n.Network);
            if (n.Obfs is not null) WritePropString("obfs"u8, n.Obfs);
            if (n.ObfsPassword is not null) WritePropString("obfsPassword"u8, n.ObfsPassword);
            if (n.PacketEncoding is not null) WritePropString("packetEncoding"u8, n.PacketEncoding);
            if (n.Password is not null) WritePropString("password"u8, n.Password);
            if (n.Plugin is not null) WritePropString("plugin"u8, n.Plugin);
            if (n.PluginOpts is not null) { WriteAsciiKey("pluginOpts"u8); WriteJsonElementDict(n.PluginOpts, skip: null); }
            WritePropInt("port"u8, n.Port);
            if (n.PortHopInterval.HasValue) WritePropInt("portHopInterval"u8, n.PortHopInterval.Value);
            if (n.ProviderName is not null) WritePropString("providerName"u8, n.ProviderName);
            if (n.RawProxy is not null) { WriteAsciiKey("rawProxy"u8); WriteJsonElementDict(n.RawProxy, skip: skipName ? "name" : null); }
            if (n.Reality is not null) { WriteAsciiKey("reality"u8); WriteRealityOptions(n.Reality); }
            if (n.Server is not null) WritePropString("server"u8, n.Server);
            if (n.Servername is not null) WritePropString("servername"u8, n.Servername);
            if (n.SkipCertVerify.HasValue) WritePropBool("skipCertVerify"u8, n.SkipCertVerify.Value);
            if (n.Tls.HasValue) WritePropBool("tls"u8, n.Tls.Value);
            if (n.Type is not null) WritePropString("type"u8, n.Type);
            if (n.Udp.HasValue) WritePropBool("udp"u8, n.Udp.Value);
            if (n.UdpRelayMode is not null) WritePropString("udpRelayMode"u8, n.UdpRelayMode);
            if (n.Up is not null) WritePropString("up"u8, n.Up);
            if (n.Username is not null) WritePropString("username"u8, n.Username);
            if (n.Uuid is not null) WritePropString("uuid"u8, n.Uuid);
            if (n.WsOpts is not null) { WriteAsciiKey("wsOpts"u8); WriteWsOptions(n.WsOpts); }
            WriteByte((byte)'}');
        }

        public void WriteSubscriptionPayload(
            List<ProxyNode>? nodes,
            List<PolicyGroup>? policyGroups,
            List<string>? clashRules,
            Dictionary<string, RuleProviderDef>? clashRuleProviders,
            Dictionary<string, Dictionary<string, JsonElement>>? clashProxyProviders,
            Dictionary<string, List<string>>? clashHosts,
            ProfileDnsConfig? clashDns,
            bool dnsChecked,
            int dnsSchemaVersion) {
            var count = 6; // clashHosts, clashProxyProviders, clashRuleProviders, clashRules, nodes, policyGroups
            if (clashDns is not null) count++;
            if (dnsChecked) count++;
            if (dnsSchemaVersion != 0) count++;

            WritePrefixed((byte)'o', count, (byte)'{');
            if (clashDns is not null) { WriteAsciiKey("clashDns"u8); WriteProfileDnsConfig(clashDns); }

            WriteAsciiKey("clashHosts"u8);
            WriteStringListDict(clashHosts);

            WriteAsciiKey("clashProxyProviders"u8);
            WriteProxyProviderDict(clashProxyProviders);

            WriteAsciiKey("clashRuleProviders"u8);
            WriteRuleProviderDict(clashRuleProviders);

            WriteAsciiKey("clashRules"u8);
            WriteStringList(clashRules);

            if (dnsChecked) WritePropBool("dnsChecked"u8, true);
            if (dnsSchemaVersion != 0) WritePropInt("dnsSchemaVersion"u8, dnsSchemaVersion);

            WriteAsciiKey("nodes"u8);
            if (nodes is null || nodes.Count == 0) {
                WriteBytes("a0[]"u8);
            } else {
                WritePrefixed((byte)'a', nodes.Count, (byte)'[');
                for (var i = 0; i < nodes.Count; i++) {
                    var node = nodes[i];
                    if (node is null) WriteNull();
                    else WriteProxyNode(node, skipName: false);
                }
                WriteByte((byte)']');
            }

            WriteAsciiKey("policyGroups"u8);
            if (policyGroups is null || policyGroups.Count == 0) {
                WriteBytes("a0[]"u8);
            } else {
                WritePrefixed((byte)'a', policyGroups.Count, (byte)'[');
                for (var i = 0; i < policyGroups.Count; i++) {
                    var group = policyGroups[i];
                    if (group is null) WriteNull();
                    else WritePolicyGroup(group);
                }
                WriteByte((byte)']');
            }

            WriteByte((byte)'}');
        }

        public string FinishHex() {
            Flush();
            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            _hash.GetHashAndReset(digest);
            return Convert.ToHexStringLower(digest);
        }
    }
}
