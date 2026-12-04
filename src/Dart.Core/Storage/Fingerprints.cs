using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Serialization;

namespace Dart.Core.Storage;

public static class Fingerprints
{
    public static string NodeFingerprint(ProxyNode node)
    {
        var json = JsonSerializer.SerializeToElement(node, DartJsonContext.Compact.ProxyNode);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        WriteJsonElementToken(sha, json, skipProperty: "name");
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    public static string ConfigFingerprint(
        IReadOnlyList<ProxyNode> nodes,
        IReadOnlyList<PolicyGroup> policyGroups,
        IReadOnlyList<string> clashRules,
        IReadOnlyDictionary<string, RuleProviderDef> ruleProviders,
        IReadOnlyDictionary<string, Dictionary<string, JsonElement>> proxyProviders,
        IReadOnlyDictionary<string, List<string>>? clashHosts = null,
        ProfileDnsConfig? clashDns = null)
    {
        var payload = new SubscriptionPayload
        {
            Nodes = nodes is List<ProxyNode> nl ? nl : [.. nodes],
            PolicyGroups = policyGroups is List<PolicyGroup> gl ? gl : [.. policyGroups],
            ClashRules = clashRules is List<string> rl ? rl : [.. clashRules],
            ClashRuleProviders = ruleProviders is Dictionary<string, RuleProviderDef> rp ? rp : new Dictionary<string, RuleProviderDef>(ruleProviders, StringComparer.Ordinal),
            ClashProxyProviders = proxyProviders is Dictionary<string, Dictionary<string, JsonElement>> pp ? pp : new Dictionary<string, Dictionary<string, JsonElement>>(proxyProviders, StringComparer.Ordinal),
            ClashHosts = clashHosts is Dictionary<string, List<string>> ch ? ch : (clashHosts != null ? new Dictionary<string, List<string>>(clashHosts, StringComparer.Ordinal) : new(StringComparer.Ordinal)),
            ClashDns = clashDns
        };
        var elem = JsonSerializer.SerializeToElement(payload, DartJsonContext.Compact.SubscriptionPayload);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        WriteJsonElementToken(sha, elem, skipProperty: null);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    public static string ConfigFingerprint(HydratedSubscription sub) =>
        ConfigFingerprint(sub.Nodes, sub.PolicyGroups, sub.ClashRules, sub.ClashRuleProviders, sub.ClashProxyProviders, sub.ClashHosts, sub.ClashDns);

    public static ProfileUpdateSummary ComputeUpdateSummary(
        HydratedSubscription current,
        HydratedSubscription next,
        string? currentHash = null,
        string? nextHash = null)
    {
        var prevHash = !string.IsNullOrEmpty(currentHash) ? currentHash
            : !string.IsNullOrEmpty(current.ConfigHash) ? current.ConfigHash
            : ConfigFingerprint(current);
        var curHash = !string.IsNullOrEmpty(nextHash) ? nextHash
            : !string.IsNullOrEmpty(next.ConfigHash) ? next.ConfigHash
            : ConfigFingerprint(next);
        var changed = !string.Equals(prevHash, curHash, StringComparison.Ordinal);

        var beforeNames = new HashSet<string>(current.Nodes.Count, StringComparer.Ordinal);
        foreach (var n in current.Nodes)
            beforeNames.Add(n.Name);

        var afterNames = new HashSet<string>(next.Nodes.Count, StringComparer.Ordinal);
        var added = 0;
        foreach (var n in next.Nodes)
        {
            if (afterNames.Add(n.Name) && !beforeNames.Contains(n.Name))
                added++;
        }

        var removed = 0;
        foreach (var name in beforeNames)
        {
            if (!afterNames.Contains(name))
                removed++;
        }

        return new ProfileUpdateSummary
        {
            Changed = changed,
            NodesAfter = next.Nodes.Count,
            NodesAdded = added,
            NodesRemoved = removed
        };
    }

    private static void WritePrefixedInt(IncrementalHash sha, byte prefix, int value, byte suffix)
    {
        Span<byte> buf = stackalloc byte[16];
        buf[0] = prefix;
        Utf8Formatter.TryFormat(value, buf[1..], out var written);
        buf[1 + written] = suffix;
        sha.AppendData(buf[..(written + 2)]);
    }

    private static void WriteStringValue(IncrementalHash sha, string s)
    {
        if (s.Length <= 80)
        {
            Span<byte> buf = stackalloc byte[256];
            var len = Encoding.UTF8.GetBytes(s, buf);
            WritePrefixedInt(sha, (byte)'s', len, (byte)':');
            sha.AppendData(buf[..len]);
            return;
        }
        var maxBytes = Encoding.UTF8.GetMaxByteCount(s.Length);
        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var len = Encoding.UTF8.GetBytes(s, rented);
            WritePrefixedInt(sha, (byte)'s', len, (byte)':');
            sha.AppendData(rented.AsSpan(0, len));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void WriteDoubleToken(IncrementalHash sha, double d)
    {
        Span<char> chars = stackalloc char[48];
        if (!d.TryFormat(chars, out var nChars, "G17", CultureInfo.InvariantCulture))
        {
            sha.AppendData("nnull;"u8);
            return;
        }
        Span<byte> buf = stackalloc byte[52];
        buf[0] = (byte)'n';
        for (var i = 0; i < nChars; i++)
            buf[1 + i] = (byte)chars[i];
        buf[1 + nChars] = (byte)';';
        sha.AppendData(buf[..(nChars + 2)]);
    }

    private static void WriteJsonElementToken(IncrementalHash sha, JsonElement elem, string? skipProperty)
    {
        switch (elem.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                sha.AppendData("null;"u8);
                break;
            case JsonValueKind.True:
                sha.AppendData("b1;"u8);
                break;
            case JsonValueKind.False:
                sha.AppendData("b0;"u8);
                break;
            case JsonValueKind.Number:
                if (elem.TryGetDouble(out var d) && double.IsFinite(d))
                    WriteDoubleToken(sha, d);
                else
                    sha.AppendData("nnull;"u8);
                break;
            case JsonValueKind.String:
                WriteStringValue(sha, elem.GetString() ?? "");
                break;
            case JsonValueKind.Array:
                WritePrefixedInt(sha, (byte)'a', elem.GetArrayLength(), (byte)'[');
                foreach (var item in elem.EnumerateArray())
                    WriteJsonElementToken(sha, item, null);
                sha.AppendData("]"u8);
                break;
            case JsonValueKind.Object:
                var props = new List<(string Name, JsonElement Value)>();
                foreach (var prop in elem.EnumerateObject())
                {
                    if (skipProperty != null && string.Equals(prop.Name, skipProperty, StringComparison.Ordinal))
                        continue;
                    if (prop.Value.ValueKind == JsonValueKind.Undefined)
                        continue;
                    props.Add((prop.Name, prop.Value));
                }
                props.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
                WritePrefixedInt(sha, (byte)'o', props.Count, (byte)'{');
                foreach (var (name, val) in props)
                {
                    WriteStringValue(sha, name);
                    var childSkip = skipProperty != null &&
                                    (string.Equals(name, "rawProxy", StringComparison.Ordinal) ||
                                     string.Equals(name, "mihomoProxy", StringComparison.Ordinal))
                        ? skipProperty
                        : null;
                    WriteJsonElementToken(sha, val, childSkip);
                }
                sha.AppendData("}"u8);
                break;
        }
    }
}
