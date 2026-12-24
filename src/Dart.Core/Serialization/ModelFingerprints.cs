using System.Buffers.Text;
using System.Globalization;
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
    public static string NodeFingerprint(ProxyNode node) =>
        HashElement(JsonSerializer.SerializeToElement(node, DartJsonContext.Compact.ProxyNode), "name");

    public static string ConfigFingerprint(HydratedSubscription sub) =>
        HashElement(JsonSerializer.SerializeToElement(sub.ToPayload(false), DartJsonContext.Compact.SubscriptionPayload), null);

    public static string ConfigPayloadFingerprint(SubscriptionPayload payload) {
        SubscriptionPayload norm = new() {
            Nodes = payload.Nodes ?? [],
            PolicyGroups = payload.PolicyGroups ?? [],
            ClashRules = payload.ClashRules ?? [],
            ClashRuleProviders = payload.ClashRuleProviders ?? new(SC.Ordinal),
            ClashProxyProviders = payload.ClashProxyProviders ?? new(SC.Ordinal),
            ClashHosts = payload.ClashHosts ?? new(SC.Ordinal),
            ClashDns = payload.ClashDns,
            DnsChecked = false,
            DnsSchemaVersion = 0,
        };
        return HashElement(JsonSerializer.SerializeToElement(norm, DartJsonContext.Compact.SubscriptionPayload), null);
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

    private static string HashElement(JsonElement el, string? skip) {
        using var buf = new PooledBufferWriter<byte>(4096);
        WriteToken(buf, el, skip);
        return Convert.ToHexStringLower(SHA256.HashData(buf.WrittenSpan));
    }

    private static void WritePrefixed(PooledBufferWriter<byte> buf, byte pre, int val, byte sfx) {
        var sp = buf.GetSpan(16);
        sp[0] = pre;
        Utf8Formatter.TryFormat(val, sp[1..], out var w);
        sp[1 + w] = sfx;
        buf.Advance(w + 2);
    }

    private static void WriteStr(PooledBufferWriter<byte> buf, string s) {
        var len = Encoding.UTF8.GetByteCount(s);
        WritePrefixed(buf, (byte)'s', len, (byte)':');
        if (len > 0) {
            Encoding.UTF8.GetBytes(s, buf.GetSpan(len));
            buf.Advance(len);
        }
    }

    private static void WriteDouble(PooledBufferWriter<byte> buf, double d) {
        var dst = buf.GetSpan(48);
        if (!d.TryFormat(dst[1..], out var n, "G17", CultureInfo.InvariantCulture)) {
            buf.Write("nnull;"u8);
            return;
        }
        dst[0] = (byte)'n';
        dst[1 + n] = (byte)';';
        buf.Advance(n + 2);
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

    private static void WriteToken(PooledBufferWriter<byte> buf, JsonElement el, string? skip) {
        switch (el.ValueKind) {
            case JsonValueKind.Null or JsonValueKind.Undefined:
                buf.Write("null;"u8);
                break;
            case JsonValueKind.True:
                buf.Write("b1;"u8);
                break;
            case JsonValueKind.False:
                buf.Write("b0;"u8);
                break;
            case JsonValueKind.Number:
                if (el.TryGetDouble(out var d) && double.IsFinite(d)) WriteDouble(buf, d);
                else buf.Write("nnull;"u8);
                break;
            case JsonValueKind.String:
                WriteStr(buf, el.GetString() ?? "");
                break;
            case JsonValueKind.Array:
                WritePrefixed(buf, (byte)'a', el.GetArrayLength(), (byte)'[');
                foreach (var x in el.EnumerateArray()) WriteToken(buf, x, null);
                buf.Write("]"u8);
                break;
            case JsonValueKind.Object:
                var props = el.EnumerateObject()
                    .Where(p => p.Value.ValueKind != JsonValueKind.Undefined
                        && (skip == null || !string.Equals(p.Name, skip, StringComparison.Ordinal)))
                    .OrderBy(static p => p.Name, SC.Ordinal)
                    .ToList();
                WritePrefixed(buf, (byte)'o', props.Count, (byte)'{');
                foreach (var p in props) {
                    WriteStr(buf, p.Name);
                    WriteToken(buf, p.Value, skip != null && p.Name is "rawProxy" or "mihomoProxy" ? skip : null);
                }
                buf.Write("}"u8);
                break;
        }
    }
}
