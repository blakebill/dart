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
            Nodes = [.. nodes],
            PolicyGroups = [.. policyGroups],
            ClashRules = [.. clashRules],
            ClashRuleProviders = new Dictionary<string, RuleProviderDef>(ruleProviders, StringComparer.Ordinal),
            ClashProxyProviders = new Dictionary<string, Dictionary<string, JsonElement>>(proxyProviders, StringComparer.Ordinal),
            ClashHosts = clashHosts != null ? new Dictionary<string, List<string>>(clashHosts, StringComparer.Ordinal) : new(StringComparer.Ordinal),
            ClashDns = clashDns?.Clone()
        };
        var elem = JsonSerializer.SerializeToElement(payload, DartJsonContext.Compact.SubscriptionPayload);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        WriteJsonElementToken(sha, elem, skipProperty: null);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    public static string ConfigFingerprint(HydratedSubscription sub) =>
        ConfigFingerprint(sub.Nodes, sub.PolicyGroups, sub.ClashRules, sub.ClashRuleProviders, sub.ClashProxyProviders, sub.ClashHosts, sub.ClashDns);

    public static ProfileUpdateSummary ComputeUpdateSummary(HydratedSubscription current, HydratedSubscription next)
    {
        var changed = !string.Equals(ConfigFingerprint(current), ConfigFingerprint(next), StringComparison.Ordinal);
        var beforeByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in current.Nodes)
            beforeByName[n.Name] = NodeFingerprint(n);

        var afterByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in next.Nodes)
            afterByName[n.Name] = NodeFingerprint(n);

        var added = 0;
        var modified = 0;
        foreach (var kv in afterByName)
        {
            if (!beforeByName.TryGetValue(kv.Key, out var prevHash))
                added++;
            else if (!string.Equals(prevHash, kv.Value, StringComparison.Ordinal))
                modified++;
        }

        var removed = 0;
        foreach (var key in beforeByName.Keys)
        {
            if (!afterByName.ContainsKey(key))
                removed++;
        }

        return new ProfileUpdateSummary
        {
            Changed = changed,
            NodesBefore = current.Nodes.Count,
            NodesAfter = next.Nodes.Count,
            NodesAdded = added,
            NodesRemoved = removed,
            NodesChanged = modified,
            GroupsBefore = current.PolicyGroups.Count,
            GroupsAfter = next.PolicyGroups.Count,
            RulesBefore = current.ClashRules.Count,
            RulesAfter = next.ClashRules.Count,
            ProvidersBefore = current.ClashProxyProviders.Count,
            ProvidersAfter = next.ClashProxyProviders.Count
        };
    }

    private static void WriteToken(IncrementalHash sha, string s)
    {
        if (s.Length <= 80)
        {
            Span<byte> buf = stackalloc byte[256];
            var len = Encoding.UTF8.GetBytes(s, buf);
            sha.AppendData(buf[..len]);
            return;
        }
        sha.AppendData(Encoding.UTF8.GetBytes(s));
    }

    private static void WriteStringValue(IncrementalHash sha, string s)
    {
        if (s.Length <= 80)
        {
            Span<byte> buf = stackalloc byte[256];
            var len = Encoding.UTF8.GetBytes(s, buf);
            WriteToken(sha, $"s{len}:");
            sha.AppendData(buf[..len]);
            return;
        }
        var bytes = Encoding.UTF8.GetBytes(s);
        WriteToken(sha, $"s{bytes.Length}:");
        sha.AppendData(bytes);
    }

    private static void WriteJsonElementToken(IncrementalHash sha, JsonElement elem, string? skipProperty)
    {
        switch (elem.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                WriteToken(sha, "null;");
                break;
            case JsonValueKind.True:
                WriteToken(sha, "b1;");
                break;
            case JsonValueKind.False:
                WriteToken(sha, "b0;");
                break;
            case JsonValueKind.Number:
                if (elem.TryGetDouble(out var d) && double.IsFinite(d))
                    WriteToken(sha, $"n{d.ToString("G17", CultureInfo.InvariantCulture)};");
                else
                    WriteToken(sha, "nnull;");
                break;
            case JsonValueKind.String:
                WriteStringValue(sha, elem.GetString() ?? "");
                break;
            case JsonValueKind.Array:
                WriteToken(sha, $"a{elem.GetArrayLength()}[");
                foreach (var item in elem.EnumerateArray())
                    WriteJsonElementToken(sha, item, null);
                WriteToken(sha, "]");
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
                props.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
                WriteToken(sha, $"o{props.Count}{{");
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
                WriteToken(sha, "}");
                break;
        }
    }
}
