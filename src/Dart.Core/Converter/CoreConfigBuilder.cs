using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Storage;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Dart.Core.Converter;

public sealed class CoreConfigBuildOptions
{
    public AppSettings Settings { get; init; } = new();
    public string? Selected { get; init; }
    public string ClashApiSecret { get; init; } = "";
    public bool KernelSmart { get; init; }
    public bool KernelSmartMode { get; init; }
    public bool HasGeoData { get; init; } = true;
    public IReadOnlyList<string> ExtraRules { get; init; } = [];
}

public sealed class BuiltCoreConfig
{
    public string Yaml { get; init; } = "";
    public int GeneratedNodes { get; init; }
    public int DroppedNodes { get; init; }
    public int IncompatibleNodes { get; init; }
    public IReadOnlyList<string> IncompatibleReasons { get; init; } = [];
    public int GeneratedRules { get; init; }
    public IReadOnlyList<string> Rules { get; init; } = [];
    public IReadOnlyList<PolicyGroup> ExpandedGroups { get; init; } = [];
    public IReadOnlyDictionary<string, string> EffectiveOverrides { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

public static partial class CoreConfigBuilder
{
    private static readonly FrozenSet<string> ValidRuleBehaviors = FrozenSet.ToFrozenSet(["domain", "ipcidr", "classical"], StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenSet<string> ValidRuleFormats = FrozenSet.ToFrozenSet(["yaml", "text", "mrs"], StringComparer.OrdinalIgnoreCase);

    internal static readonly FrozenSet<string> SupportedMihomoProxyTypes = FrozenSet.ToFrozenSet(
    [
        "ss", "ssr", "vmess", "vless", "trojan", "snell", "http", "socks5",
        "hysteria", "hysteria2", "tuic", "wireguard", "ssh", "mieru", "anytls", "sudoku", "masque", "direct", "dns", "reject"
    ], StringComparer.Ordinal);

    private static readonly FrozenSet<string> SupportedFletchProxyTypes = FrozenSet.ToFrozenSet(
    [
        "direct", "reject", "reject-drop", "socks5", "http",
        "ss", "trojan", "vless", "vmess", "anytls", "hysteria2", "tuic"
    ], StringComparer.Ordinal);

    private static readonly FrozenSet<string> SupportedFletchSsCiphers = FrozenSet.ToFrozenSet(
    [
        "aes-128-gcm",
        "aes-256-gcm",
        "chacha20-ietf-poly1305",
        "chacha20-poly1305",
        "2022-blake3-aes-128-gcm",
        "2022-blake3-aes-256-gcm",
        "2022-blake3-chacha20-poly1305"
    ], StringComparer.OrdinalIgnoreCase);

    public static string NormalizeProxyType(ProxyNode node)
    {
        var rawType = node.Type;
        if (node.RawProxy is { Count: > 0 } &&
            node.RawProxy.TryGetValue("type", out var typeEl) &&
            typeEl.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(typeEl.GetString()))
        {
            rawType = typeEl.GetString()!;
        }

        return (rawType ?? "").Trim().ToLowerInvariant() switch
        {
            "shadowsocks" => "ss",
            "hy2" => "hysteria2",
            "socks" => "socks5",
            "https" => "http",
            var t => t
        };
    }

    public static bool IsNodeSupportedByCore(ProxyNode node, string? coreType, out string? reason)
    {
        reason = null;
        if (AppConstants.NormalizeCoreType(coreType) != AppConstants.CoreTypeFletch)
            return true;

        var normType = NormalizeProxyType(node);
        if (string.IsNullOrEmpty(normType) || !SupportedFletchProxyTypes.Contains(normType))
        {
            reason = string.IsNullOrEmpty(normType) ? "protocol:unknown" : $"protocol:{normType}";
            return false;
        }

        if (normType == "vless")
        {
            if (HasRealityOptions(node))
            {
                reason = "vless-reality";
                return false;
            }

            var flow = ExtractNodeFlow(node);
            if (!string.IsNullOrEmpty(flow) &&
                (flow.Contains("xtls-rprx-vision", StringComparison.OrdinalIgnoreCase) ||
                 flow.StartsWith("xtls-", StringComparison.OrdinalIgnoreCase)))
            {
                reason = "vless-vision";
                return false;
            }
        }
        else if (normType == "ss")
        {
            var cipher = ExtractNodeStringProp(node, "cipher", node.Cipher);
            if (!string.IsNullOrWhiteSpace(cipher) && !SupportedFletchSsCiphers.Contains(cipher.Trim()))
            {
                reason = $"ss-cipher:{cipher.Trim().ToLowerInvariant()}";
                return false;
            }
        }

        return true;
    }

    public static string FormatCompatibilityReason(string? reason, bool isEn)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return isEn ? "Unsupported" : "暂不支持";

        if (reason == "vless-reality")
            return "VLESS Reality";
        if (reason == "vless-vision")
            return "VLESS Vision";
        if (reason.StartsWith("protocol:", StringComparison.Ordinal))
            return reason["protocol:".Length..].ToUpperInvariant();
        if (reason.StartsWith("ss-cipher:", StringComparison.Ordinal))
            return $"SS ({reason["ss-cipher:".Length..]})";
        return reason;
    }

    public static string FormatCompatibilityReasonSummary(IEnumerable<string> reasons, bool isEn)
    {
        var labels = reasons
            .Where(static r => !string.IsNullOrWhiteSpace(r))
            .Select(r => FormatCompatibilityReason(r, isEn))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return labels.Count == 0
            ? (isEn ? "unsupported protocol" : "暂不支持的协议")
            : string.Join(isEn ? ", " : "、", labels);
    }

    private static bool HasRealityOptions(ProxyNode node)
    {
        if (node.Reality != null &&
            (!string.IsNullOrWhiteSpace(node.Reality.PublicKey) || !string.IsNullOrWhiteSpace(node.Reality.ShortId)))
        {
            return true;
        }

        if (node.RawProxy is { Count: > 0 } &&
            node.RawProxy.TryGetValue("reality-opts", out var el) &&
            el.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in el.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                    return true;
                if (prop.Value.ValueKind is JsonValueKind.Number or JsonValueKind.True)
                    return true;
            }
        }

        return false;
    }

    private static string? ExtractNodeFlow(ProxyNode node) =>
        ExtractNodeStringProp(node, "flow", node.Flow);

    private static string? ExtractNodeStringProp(ProxyNode node, string rawKey, string? typedFallback)
    {
        if (node.RawProxy is { Count: > 0 } &&
            node.RawProxy.TryGetValue(rawKey, out var el) &&
            el.ValueKind == JsonValueKind.String)
        {
            var raw = el.GetString();
            if (!string.IsNullOrWhiteSpace(raw))
                return raw.Trim();
        }
        return string.IsNullOrWhiteSpace(typedFallback) ? null : typedFallback.Trim();
    }

    public static BuiltCoreConfig Build(HydratedSubscription profile, CoreConfigBuildOptions options)
    {
        var s = options.Settings;
        var effectiveCore = AppConstants.NormalizeCoreType(s.CoreType);
        var nodeEntries = new List<(ProxyNode Node, YamlMappingNode ProxyMap, string Name)>();
        var dropped = 0;
        var incompatibleCount = 0;
        var incompatibleReasons = new HashSet<string>(StringComparer.Ordinal);

        foreach (var n in profile.Nodes)
        {
            if (!IsNodeSupportedByCore(n, effectiveCore, out var compatReason))
            {
                dropped++;
                incompatibleCount++;
                if (!string.IsNullOrEmpty(compatReason))
                    incompatibleReasons.Add(compatReason);
                continue;
            }

            var map = NodeToClashProxyMap(n);
            if (map == null)
            {
                dropped++;
                continue;
            }
            nodeEntries.Add((n, map, n.Name));
        }

        DeduplicateProxyMaps(nodeEntries);
        var proxyNames = nodeEntries.Select(e => e.Name).ToList();
        var proxyProviders = ProxyProviderValidator.NormalizeProxyProviders(profile.ClashProxyProviders);
        var providerNames = proxyProviders.Keys.ToList();

        if (proxyNames.Count == 0 && providerNames.Count == 0)
        {
            if (effectiveCore == AppConstants.CoreTypeFletch && incompatibleCount > 0)
            {
                var isEn = string.Equals(s.Language, "en", StringComparison.OrdinalIgnoreCase);
                var summary = FormatCompatibilityReasonSummary(incompatibleReasons, isEn);
                throw new InvalidOperationException(isEn
                    ? $"All {incompatibleCount} node(s) in this profile are not yet supported by Fletch ({summary}). Switch back to Mihomo core to use them."
                    : $"当前配置中的全部 {incompatibleCount} 个节点暂不被 Fletch 内核支持（{summary}），可一键切回 Mihomo 内核使用。");
            }
            throw new InvalidOperationException("No supported proxy nodes or proxy-providers are available in the active profile.");
        }

        var routableProxyNames = FilterNonInfoProxyNames(proxyNames);
        var routableNameSet = routableProxyNames.ToHashSet(StringComparer.Ordinal);
        var routableNodes = nodeEntries.Where(e => routableNameSet.Contains(e.Name)).Select(e => e.Node).ToList();
        var routableSmartProxyNames = NodeRegionDetector.FilterSmartRegionMembers(
            routableNodes,
            routableProxyNames,
            s.SmartRegions);
        var customFallbackNames = ResolveCustomFallbackMembers(
            profile.FallbackNodes,
            nodeEntries.Select(e => (e.Node, e.Name)).ToList());
        var hasCustomFallback = customFallbackNames.Count > 0;
        var fallbackProxyNames = hasCustomFallback ? customFallbackNames : routableProxyNames;
        var fallbackProviderNames = hasCustomFallback ? new List<string>() : providerNames;

        var sourceGroupsRaw = s.UseBuiltinRules ? [] : profile.PolicyGroups;
        var preparedGroups = PolicyGroupNormalizer.PrepareSourcePolicyGroups(sourceGroupsRaw, proxyNames, providerNames);
        var effectiveOverrides = BuildEffectiveOverrides(preparedGroups, s.RuleOverrides);
        var sourceGroups = PolicyGroupNormalizer.ApplySourceGroupSelections(preparedGroups, proxyNames, s.RuleGroupSelections);
        var sourceGroupNames = sourceGroups.Select(g => g.Name).ToHashSet(StringComparer.Ordinal);

        var availableTargets = new HashSet<string>(StringComparer.Ordinal)
        {
            AppConstants.AutoGroup,
            AppConstants.SmartGroup,
            AppConstants.FallbackGroup
        };
        foreach (var p in proxyNames) availableTargets.Add(p);
        foreach (var g in sourceGroupNames) availableTargets.Add(g);

        var ruleProviders = s.UseBuiltinRules
            ? new Dictionary<string, RuleProviderDef>(StringComparer.Ordinal)
            : NormalizeRuleProviders(profile.ClashRuleProviders, effectiveOverrides, availableTargets);
        var availableRuleProviders = ruleProviders.Keys.ToHashSet(StringComparer.Ordinal);

        var latencyUrl = string.IsNullOrWhiteSpace(s.TestUrl) ? AppConstants.DefaultTestUrl : s.TestUrl.Trim();
        var proxyMembers = new List<string>
        {
            AppConstants.AutoGroup,
            AppConstants.SmartGroup,
            AppConstants.FallbackGroup
        };
        proxyMembers.AddRange(proxyNames);
        proxyMembers.Add("DIRECT");

        var defaultProxy = !string.IsNullOrEmpty(options.Selected) &&
                           (proxyMembers.Contains(options.Selected, StringComparer.Ordinal) ||
                            options.Selected.Equals("direct", StringComparison.OrdinalIgnoreCase))
            ? (options.Selected.Equals("direct", StringComparison.OrdinalIgnoreCase) ? "DIRECT" : options.Selected)
            : AppConstants.AutoGroup;

        var manualProxies = new List<string>(proxyMembers.Count) { defaultProxy };
        foreach (var m in proxyMembers)
        {
            if (!string.Equals(m, defaultProxy, StringComparison.Ordinal))
                manualProxies.Add(m);
        }

        // Assemble rules + detect process rules inline in a single pass
        var (rules, hasProcessRules) = AssembleRules(
            s,
            options.HasGeoData,
            options.ExtraRules,
            s.UseBuiltinRules ? [] : profile.ClashRules,
            effectiveOverrides,
            availableRuleProviders,
            availableTargets);

        var ipv6DisabledByStrategy = string.Equals(s.DnsStrategy, "ipv4_only", StringComparison.OrdinalIgnoreCase);
        var effectiveIpv6 = s.EnableIpv6 && !ipv6DisabledByStrategy;

        // Root YAML Mapping
        var root = new YamlMappingNode();
        AddScalar(root, "mixed-port", s.MixedPort);
        AddScalar(root, "allow-lan", false);
        AddScalar(root, "mode", s.ClashMode switch
        {
            "global" => "global",
            "direct" => "direct",
            _ => "rule"
        });
        AddScalar(root, "log-level", AppConstants.ToKernelLogLevel(s.LogLevel, s.CoreType));
        AddScalar(root, "ipv6", effectiveIpv6);
        AddScalar(root, "find-process-mode", hasProcessRules ? "strict" : "off");
        AddScalar(root, "tcp-concurrent", true);
        AddScalar(root, "unified-delay", true);
        AddScalar(root, "keep-alive-idle", 15);
        AddScalar(root, "keep-alive-interval", 15);
        AddScalar(root, "geodata-mode", true);
        AddScalar(root, "geodata-loader", "memconservative");
        AddScalar(root, "geo-auto-update", false);
        AddScalar(root, "external-controller", $"127.0.0.1:{s.ClashApiPort}");
        if (!string.IsNullOrEmpty(options.ClashApiSecret))
            AddScalar(root, "secret", options.ClashApiSecret);

        var profileMap = new YamlMappingNode();
        AddScalar(profileMap, "store-selected", false);
        AddScalar(profileMap, "store-fake-ip", true);
        root.Add("profile", profileMap);

        root.Add("sniffer", BuildSnifferMapping());

        var (tunInet4, fakeIpRange) = s.EnableTun
            ? Dart.Core.SystemIntegration.TunAdapterService.ResolveAvailableTunSubnet()
            : ("198.18.0.1/30", "198.18.0.1/16");

        var profileHosts = s.UseProfileDns ? profile.ClashHosts : null;
        var profileDns = s.UseProfileDns ? profile.ClashDns : null;
        if (profileHosts is { Count: > 0 })
        {
            var hostsMap = BuildHostsMapping(profileHosts);
            if (hostsMap.Children.Count > 0)
                root.Add("hosts", hostsMap);
        }

        root.Add("dns", BuildDnsMapping(
            s,
            effectiveIpv6,
            fakeIpRange,
            options.HasGeoData,
            profileDns,
            profileHosts,
            nodeEntries.Select(e => e.Node).ToList(),
            effectiveOverrides,
            availableRuleProviders,
            availableTargets));
        if (s.EnableTun)
            root.Add("tun", BuildTunMapping(tunInet4, effectiveIpv6, s.TunStrictRoute, s.TunStack, s.TunMtu));

        string? outboundIpVersion = null;
        if (string.Equals(s.DnsStrategy, "ipv4_only", StringComparison.OrdinalIgnoreCase))
        {
            outboundIpVersion = "ipv4";
        }
        else if (effectiveIpv6)
        {
            outboundIpVersion = s.DnsStrategy.ToLowerInvariant() switch
            {
                "prefer_ipv6" => "ipv6-prefer",
                "ipv6_only" => "ipv6",
                "prefer_ipv4" => "ipv4-prefer",
                _ => null
            };
        }

        var proxiesSeq = new YamlSequenceNode();
        foreach (var entry in nodeEntries)
        {
            if (!string.IsNullOrEmpty(outboundIpVersion) && !HasMappingKey(entry.ProxyMap, "ip-version"))
                AddScalar(entry.ProxyMap, "ip-version", outboundIpVersion);
            proxiesSeq.Add(entry.ProxyMap);
        }
        root.Add("proxies", proxiesSeq);

        if (proxyProviders.Count > 0)
        {
            var ppMap = new YamlMappingNode();
            foreach (var (name, def) in proxyProviders)
                ppMap.Add(QuoteIfNeeded(name), JsonDictionaryToYamlMapping(def));
            root.Add("proxy-providers", ppMap);
        }

        var groupsSeq = BuildProxyGroupsSequence(
            manualProxies,
            routableProxyNames,
            routableSmartProxyNames,
            fallbackProxyNames,
            providerNames,
            fallbackProviderNames,
            sourceGroups,
            latencyUrl,
            s.SmartMode,
            options.KernelSmart,
            options.KernelSmartMode,
            isFletch: effectiveCore == AppConstants.CoreTypeFletch);
        root.Add("proxy-groups", groupsSeq);

        if (ruleProviders.Count > 0)
        {
            var rpMap = new YamlMappingNode();
            foreach (var (name, rp) in ruleProviders)
            {
                var item = new YamlMappingNode();
                AddScalar(item, "type", rp.Type);
                AddScalar(item, "behavior", rp.Behavior);
                AddScalar(item, "url", rp.Url);
                AddScalar(item, "format", rp.Format);
                if (!string.IsNullOrEmpty(rp.Path)) AddScalar(item, "path", rp.Path);
                if (rp.Interval is > 0) AddScalar(item, "interval", rp.Interval.Value);
                if (!string.IsNullOrEmpty(rp.Proxy)) AddScalar(item, "proxy", rp.Proxy);
                rpMap.Add(QuoteIfNeeded(name), item);
            }
            root.Add("rule-providers", rpMap);
        }

        var yaml = SerializeYamlDocumentWithRules(root, rules);
        return new BuiltCoreConfig
        {
            Yaml = yaml,
            GeneratedNodes = nodeEntries.Count,
            DroppedNodes = dropped,
            IncompatibleNodes = incompatibleCount,
            IncompatibleReasons = incompatibleReasons.OrderBy(r => r, StringComparer.Ordinal).ToList(),
            GeneratedRules = rules.Count,
            Rules = rules,
            ExpandedGroups = sourceGroups,
            EffectiveOverrides = effectiveOverrides
        };
    }

    private static string SerializeYamlDocumentWithRules(YamlMappingNode root, IReadOnlyList<string>? rules)
    {
        var estimatedChars = 16384 + (rules != null ? rules.Count * 42 : 0);
        var sb = new StringBuilder(estimatedChars);
        WriteYamlMapping(sb, root, indent: 0, firstInline: false);

        if (rules != null)
        {
            if (rules.Count == 0)
            {
                sb.Append("rules: []\n");
            }
            else
            {
                sb.Append("rules:\n");
                for (var i = 0; i < rules.Count; i++)
                {
                    sb.Append("  - ");
                    AppendYamlRuleScalar(sb, rules[i]);
                    sb.Append('\n');
                }
            }
        }

        return sb.ToString();
    }

    private static void WriteYamlMapping(StringBuilder sb, YamlMappingNode map, int indent, bool firstInline)
    {
        var idx = 0;
        foreach (var kv in map.Children)
        {
            if (!(firstInline && idx == 0) && indent > 0)
                sb.Append(' ', indent);
            idx++;

            AppendYamlNodeScalar(sb, (YamlScalarNode)kv.Key);
            sb.Append(':');
            switch (kv.Value)
            {
                case YamlScalarNode sc:
                    sb.Append(' ');
                    AppendYamlNodeScalar(sb, sc);
                    sb.Append('\n');
                    break;
                case YamlSequenceNode seq:
                    if (seq.Children.Count == 0)
                        sb.Append(" []\n");
                    else
                    {
                        sb.Append('\n');
                        WriteYamlSequence(sb, seq, indent + 2);
                    }
                    break;
                case YamlMappingNode childMap:
                    if (childMap.Children.Count == 0)
                        sb.Append(" {}\n");
                    else
                    {
                        sb.Append('\n');
                        WriteYamlMapping(sb, childMap, indent + 2, firstInline: false);
                    }
                    break;
                default:
                    sb.Append(" null\n");
                    break;
            }
        }
    }

    private static void WriteYamlSequence(StringBuilder sb, YamlSequenceNode seq, int indent)
    {
        foreach (var item in seq.Children)
        {
            if (indent > 0)
                sb.Append(' ', indent);
            switch (item)
            {
                case YamlScalarNode sc:
                    sb.Append("- ");
                    AppendYamlNodeScalar(sb, sc);
                    sb.Append('\n');
                    break;
                case YamlMappingNode m:
                    if (m.Children.Count == 0)
                        sb.Append("- {}\n");
                    else
                    {
                        sb.Append("- ");
                        WriteYamlMapping(sb, m, indent + 2, firstInline: true);
                    }
                    break;
                case YamlSequenceNode nested:
                    if (nested.Children.Count == 0)
                        sb.Append("- []\n");
                    else
                    {
                        sb.Append("-\n");
                        WriteYamlSequence(sb, nested, indent + 2);
                    }
                    break;
                default:
                    sb.Append("- null\n");
                    break;
            }
        }
    }

    private static void AppendYamlNodeScalar(StringBuilder sb, YamlScalarNode node)
    {
        var val = node.Value ?? "";
        if (node.Style == ScalarStyle.DoubleQuoted || val.IndexOfAny(['\r', '\n', '\t', '\0']) >= 0)
            AppendDoubleQuotedYaml(sb, val);
        else if (node.Style == ScalarStyle.SingleQuoted)
            AppendSingleQuotedYaml(sb, val);
        else
            sb.Append(val);
    }

    private static void AppendYamlRuleScalar(StringBuilder sb, string rule)
    {
        if (rule.Length == 0)
        {
            sb.Append("''");
            return;
        }
        var needsSingle = char.IsWhiteSpace(rule[0]) || char.IsWhiteSpace(rule[^1]) ||
                          rule[0] is '\'' or '"' or '&' or '*' or '!' or '|' or '>' or '%' or '@' or '`' or '[' or ']' or '{' or '}' or ',' or '?' or '-' or ':' or '#' ||
                          rule[^1] == ':';
        for (var i = 0; i < rule.Length; i++)
        {
            var c = rule[i];
            if (c is '\r' or '\n' or '\t' or '\0')
            {
                AppendDoubleQuotedYaml(sb, rule);
                return;
            }
            if (!needsSingle &&
                ((c == ':' && i + 1 < rule.Length && rule[i + 1] == ' ') ||
                 (c == '#' && i > 0 && rule[i - 1] == ' ')))
            {
                needsSingle = true;
            }
        }

        if (needsSingle)
            AppendSingleQuotedYaml(sb, rule);
        else
            sb.Append(rule);
    }

    private static void AppendDoubleQuotedYaml(StringBuilder sb, string value)
    {
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                default:
                    if (c < 0x20)
                        sb.Append("\\x").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    private static void AppendSingleQuotedYaml(StringBuilder sb, string value)
    {
        sb.Append('\'');
        if (!value.Contains('\''))
        {
            sb.Append(value);
        }
        else
        {
            foreach (var c in value)
            {
                if (c == '\'') sb.Append("''");
                else sb.Append(c);
            }
        }
        sb.Append('\'');
    }

    private static List<string> FilterNonInfoProxyNames(IReadOnlyList<string> proxyNames)
    {
        if (proxyNames.Count == 0)
            return [];
        var filtered = proxyNames.Where(static n => !PolicyGroupNormalizer.IsInfoPseudoNodeName(n)).ToList();
        return filtered.Count > 0 ? filtered : [.. proxyNames];
    }

    public static List<string> ResolveCustomFallbackNames(HydratedSubscription? profile, string? coreType) =>
        profile == null ? [] : ResolveCustomFallbackNames(profile.FallbackNodes, profile.Nodes, coreType);

    public static List<string> ResolveCustomFallbackNames(
        IReadOnlyList<FallbackNodeEntry>? configured,
        IReadOnlyList<ProxyNode>? nodes,
        string? coreType)
    {
        if (configured is not { Count: > 0 } || nodes is not { Count: > 0 })
            return [];

        var effectiveCore = AppConstants.NormalizeCoreType(coreType);
        var available = new List<(ProxyNode Node, string EffectiveName)>(nodes.Count);
        foreach (var n in nodes)
        {
            if (n == null || string.IsNullOrWhiteSpace(n.Name))
                continue;
            if (!IsNodeSupportedByCore(n, effectiveCore, out _))
                continue;
            available.Add((n, n.Name));
        }
        return ResolveCustomFallbackMembers(configured, available);
    }

    internal static List<string> ResolveCustomFallbackMembers(
        IReadOnlyList<FallbackNodeEntry>? configured,
        IReadOnlyList<(ProxyNode Node, string EffectiveName)> availableEntries)
    {
        if (configured is not { Count: > 0 } || availableEntries.Count == 0)
            return [];

        var byEffectiveName = new Dictionary<string, string>(availableEntries.Count, StringComparer.Ordinal);
        var byRawName = new Dictionary<string, string>(availableEntries.Count, StringComparer.Ordinal);
        foreach (var (node, effectiveName) in availableEntries)
        {
            if (!string.IsNullOrWhiteSpace(effectiveName))
                byEffectiveName.TryAdd(effectiveName, effectiveName);
            if (!string.IsNullOrWhiteSpace(node.Name))
                byRawName.TryAdd(node.Name, effectiveName);
        }

        // Compute SHA-256 node fingerprints lazily only if an entry misses both effective and raw name lookups.
        Dictionary<string, string>? byFingerprint = null;
        var resolved = new List<string>(configured.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in configured)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.Name))
                continue;

            string? matched = null;
            if (byEffectiveName.TryGetValue(entry.Name, out var exact))
                matched = exact;
            else if (byRawName.TryGetValue(entry.Name, out var rawMatched))
                matched = rawMatched;
            else if (!string.IsNullOrWhiteSpace(entry.Fingerprint))
            {
                if (byFingerprint == null)
                {
                    byFingerprint = new Dictionary<string, string>(availableEntries.Count, StringComparer.Ordinal);
                    foreach (var (node, effectiveName) in availableEntries)
                    {
                        var fp = Fingerprints.NodeFingerprint(node);
                        if (!string.IsNullOrEmpty(fp))
                            byFingerprint.TryAdd(fp, effectiveName);
                    }
                }
                if (byFingerprint.TryGetValue(entry.Fingerprint, out var fpMatched))
                    matched = fpMatched;
            }

            if (!string.IsNullOrEmpty(matched) && seen.Add(matched))
                resolved.Add(matched);
        }

        return resolved;
    }

    private static YamlMappingNode BuildSnifferMapping()
    {
        var sniffer = new YamlMappingNode();
        AddScalar(sniffer, "enable", true);
        AddScalar(sniffer, "force-dns-mapping", true);
        AddScalar(sniffer, "parse-pure-ip", true);
        AddScalar(sniffer, "override-destination", true);

        var sniff = new YamlMappingNode();

        var http = new YamlMappingNode();
        http.Add("ports", new YamlSequenceNode(
            new YamlScalarNode("80"),
            QuoteIfNeeded("8080-8880")));
        AddScalar(http, "override-destination", true);
        sniff.Add("HTTP", http);

        var tls = new YamlMappingNode();
        tls.Add("ports", new YamlSequenceNode(
            new YamlScalarNode("443"),
            new YamlScalarNode("8443")));
        sniff.Add("TLS", tls);

        var quic = new YamlMappingNode();
        quic.Add("ports", new YamlSequenceNode(
            new YamlScalarNode("443"),
            new YamlScalarNode("8443")));
        sniff.Add("QUIC", quic);

        sniffer.Add("sniff", sniff);
        AddStringSeq(sniffer, "skip-domain", ["Mijia Cloud", "+.push.apple.com"]);
        AddStringSeq(sniffer, "skip-dst-address", [
            "127.0.0.0/8",
            "10.0.0.0/8",
            "172.16.0.0/12",
            "192.168.0.0/16",
            "169.254.0.0/16",
            "fc00::/7",
            "fe80::/10"
        ]);
        return sniffer;
    }

    private static YamlMappingNode BuildHostsMapping(IReadOnlyDictionary<string, List<string>> hosts)
    {
        var map = new YamlMappingNode();
        foreach (var (rawKey, rawValues) in hosts)
        {
            if (map.Children.Count >= 4096) break;
            if (string.IsNullOrWhiteSpace(rawKey) || rawValues is not { Count: > 0 })
                continue;
            var key = rawKey.Trim();
            if (key.Length > 512 || key.IndexOfAny(['\r', '\n']) >= 0)
                continue;
            var cleaned = BuildDistinctList(rawValues.Where(static v => !string.IsNullOrWhiteSpace(v) && v.IndexOfAny(['\r', '\n']) < 0));
            if (cleaned.Count == 1)
                map.Add(QuoteIfNeeded(key), QuoteIfNeeded(cleaned[0]));
            else if (cleaned.Count > 1)
                AddStringSeq(map, key, cleaned);
        }
        return map;
    }

    private static readonly FrozenSet<string> WellKnownDomesticDnsHosts = FrozenSet.ToFrozenSet(
    [
        "223.5.5.5", "223.6.6.6",
        "119.29.29.29", "119.28.28.28",
        "114.114.114.114", "114.114.115.115",
        "180.76.76.76", "1.2.4.8",
        "2400:3200::1", "2400:3200:baba::1", "2402:4e00::",
        "dns.alidns.com", "doh.pub", "sm2.doh.pub", "dot.pub"
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> WellKnownForeignPublicDnsHosts = FrozenSet.ToFrozenSet(
    [
        "1.1.1.1", "1.0.0.1",
        "8.8.8.8", "8.8.4.4",
        "9.9.9.9", "149.112.112.112",
        "208.67.222.222", "208.67.220.220",
        "2606:4700:4700::1111", "2606:4700:4700::1001",
        "2001:4860:4860::8888", "2001:4860:4860::8844",
        "cloudflare-dns.com", "one.one.one.one",
        "dns.google", "dns.quad9.net", "doh.opendns.com"
    ], StringComparer.OrdinalIgnoreCase);

    private static YamlMappingNode BuildDnsMapping(
        AppSettings s,
        bool effectiveIpv6,
        string fakeIpRange,
        bool hasGeoData,
        ProfileDnsConfig? profileDns,
        IReadOnlyDictionary<string, List<string>>? profileHosts,
        IReadOnlyList<ProxyNode> activeNodes,
        Dictionary<string, string> effectiveOverrides,
        HashSet<string> availableRuleProviders,
        HashSet<string> availableTargets)
    {
        var dns = new YamlMappingNode();
        var dnsIpv6 = effectiveIpv6;

        var localPrimary = string.IsNullOrWhiteSpace(s.DnsLocal) ? AppConstants.DefaultDnsLocal : s.DnsLocal.Trim();
        var remotePrimary = string.IsNullOrWhiteSpace(s.DnsRemote) ? AppConstants.DefaultDnsRemote : s.DnsRemote.Trim();
        var localIsDefault = string.Equals(localPrimary, AppConstants.DefaultDnsLocal, StringComparison.OrdinalIgnoreCase);
        var remoteIsDefault = string.Equals(remotePrimary, AppConstants.DefaultDnsRemote, StringComparison.OrdinalIgnoreCase);

        // Fast concurrent domestic resolvers (UDP ~10ms + DoH backup) prevent single-DoH stalls on DIRECT pages.
        var fastDomestic = BuildDistinctList(localIsDefault
            ? ["223.5.5.5", "119.29.29.29", AppConstants.DefaultDnsLocal, "https://doh.pub/dns-query"]
            : [localPrimary, "223.5.5.5", "119.29.29.29"]);
        var domesticDirectTagged = fastDomestic.Select(static r => WithDetourIfUnset(r, "DIRECT")).ToList();
        var systemAndDomestic = BuildDistinctList(["system", "223.5.5.5", "119.29.29.29"]);
        var systemAndDomesticTagged = BuildDistinctList(["system", "223.5.5.5#DIRECT", "119.29.29.29#DIRECT"]);
        var proxyDnsDetour = !string.Equals(s.ClashMode, "direct", StringComparison.OrdinalIgnoreCase);
        var rawRemoteResolvers = BuildDistinctList(remoteIsDefault
            ? [AppConstants.DefaultDnsRemote, "https://8.8.8.8/dns-query"]
            : [remotePrimary]);
        var remoteResolvers = proxyDnsDetour
            ? rawRemoteResolvers
                .Select(static r => IsWellKnownDomesticDnsServer(r)
                    ? WithDetourIfUnset(r, "DIRECT")
                    : WithDetourIfUnset(r, AppConstants.GlobalGroup))
                .ToList()
            : rawRemoteResolvers;
        var localPolicyList = s.EnableTun ? domesticDirectTagged : systemAndDomesticTagged;

        var useProfileDns = s.UseProfileDns && profileDns is { HasAnyEffectiveEntries: true };
        var listenPort = useProfileDns ? ExtractListenPort(profileDns!.Listen) : null;

        var profDefault = useProfileDns
            ? SanitizeProfileDnsList(profileDns!.DefaultNameserver, listenPort, s.EnableTun, proxyDnsDetour, effectiveOverrides, availableTargets)
            : [];
        var profNameserver = useProfileDns
            ? SanitizeProfileDnsList(profileDns!.Nameserver, listenPort, s.EnableTun, proxyDnsDetour, effectiveOverrides, availableTargets)
            : [];
        var profProxyServer = useProfileDns
            ? SanitizeProfileDnsList(profileDns!.ProxyServerNameserver, listenPort, s.EnableTun, proxyDnsDetour, effectiveOverrides, availableTargets)
            : [];
        var profPolicy = useProfileDns
            ? SanitizeProfileNameserverPolicy(profileDns!.NameserverPolicy, listenPort, s.EnableTun, proxyDnsDetour, hasGeoData, availableRuleProviders, effectiveOverrides, availableTargets)
            : new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var profFakeIpFilter = useProfileDns
            ? SanitizeFakeIpFilterList(profileDns!.FakeIpFilter, hasGeoData, availableRuleProviders)
            : [];

        var hostDomains = s.UseProfileDns && profileHosts is { Count: > 0 }
            ? profileHosts.Keys.Where(static k => !string.IsNullOrWhiteSpace(k) && k.IndexOfAny(['\r', '\n']) < 0).Select(static k => k.Trim()).ToList()
            : [];

        // Collect node domains + follow hosts: domain-to-domain alias chains so profile private DNS
        // is strictly scoped to node domains (and targeted private suffixes) rather than global traffic.
        var (nodeDomains, staticIpHostDomains, hostIpKeys) = CollectNodeDomainsAndHostMappings(
            activeNodes,
            s.UseProfileDns ? profileHosts : null);

        var targetedProfPolicy = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (useProfileDns && !s.EnableDnsOverride)
        {
            foreach (var (rawKey, servers) in profPolicy)
            {
                var explicitParts = rawKey
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(IsExplicitTargetedPolicyPart)
                    .ToList();
                if (explicitParts.Count > 0 && servers.Count > 0)
                    targetedProfPolicy[string.Join(',', explicitParts)] = servers;
            }
        }

        var privateNodeResolvers = new List<string>();
        if (useProfileDns && !s.EnableDnsOverride)
        {
            var candidateNodeDns = profProxyServer.Count > 0 ? profProxyServer : profNameserver;
            privateNodeResolvers = BuildDistinctList(
                candidateNodeDns
                    .Where(static srv => !IsWellKnownPublicDnsServer(srv))
                    .Select(ForceDirectDetour));
        }

        // Gather non-IP hostnames of private DNS servers so they never map to themselves (bootstrap deadlock guard).
        var privateResolverHostSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var privateResolverHosts = new List<string>();
        void TrackPrivateResolverHost(string server)
        {
            var h = NormalizeDomainToken(ExtractDnsServerHost(server));
            if (!string.IsNullOrEmpty(h) && privateResolverHostSet.Add(h))
                privateResolverHosts.Add(h);
        }
        foreach (var srv in privateNodeResolvers)
            TrackPrivateResolverHost(srv);
        foreach (var (policyKey, servers) in targetedProfPolicy)
        {
            if (nodeDomains.Any(d => PolicyKeyMatchesDomain(policyKey, d)))
            {
                foreach (var srv in servers)
                    TrackPrivateResolverHost(srv);
            }
        }

        if (privateResolverHostSet.Count > 0)
            nodeDomains.RemoveAll(d => privateResolverHostSet.Contains(d));

        AddScalar(dns, "enable", true);
        AddScalar(dns, "ipv6", dnsIpv6);
        AddScalar(dns, "use-hosts", true);
        AddScalar(dns, "use-system-hosts", true);
        AddScalar(dns, "respect-rules", true);

        if (s.EnableTun)
        {
            AddScalar(dns, "enhanced-mode", "fake-ip");
            AddScalar(dns, "fake-ip-range", fakeIpRange);
            if (effectiveIpv6)
                AddScalar(dns, "fake-ip-range6", "fc00::/18");

            var baselineFilter = new List<string>
            {
                "*.lan", "*.local", "localhost", "localhost.*",
                "time.*.com", "ntp.*.com",
                "+.msftconnecttest.com", "+.msftncsi.com",
                "+.stun.*.*", "+.stun.*.*.*", "+.stun.*.*.*.*",
                "+.market.xiaomi.com"
            };
            if (hasGeoData)
            {
                baselineFilter.Add("geosite:private");
                baselineFilter.Add("geosite:cn");
            }

            var extraFilter = s.EnableDnsOverride
                ? profFakeIpFilter.Concat(hostDomains)
                : profFakeIpFilter.Concat(hostDomains).Concat(nodeDomains).Concat(privateResolverHosts);
            var mergedFilter = BuildDistinctList(extraFilter.Concat(baselineFilter));
            AddStringSeq(dns, "fake-ip-filter", mergedFilter);
        }
        else
        {
            AddScalar(dns, "enhanced-mode", "redir-host");
        }

        if (s.EnableDnsOverride)
        {
            AddStringSeq(dns, "default-nameserver", ["223.5.5.5", "119.29.29.29"]);
            AddStringSeq(dns, "proxy-server-nameserver", fastDomestic);
            AddStringSeq(dns, "direct-nameserver", fastDomestic);
            if (hasGeoData)
            {
                var policy = new YamlMappingNode();
                AddStringSeq(policy, "geosite:cn,private", domesticDirectTagged);
                dns.Add("nameserver-policy", policy);
            }
            AddStringSeq(dns, "nameserver", remoteResolvers);
            return dns;
        }

        // Clean global split DNS: domestic traffic uses fast domestic DNS, overseas traffic uses remote DoH,
        // while profile private DNS is scoped exclusively to proxy node domains & targeted private suffixes.
        var defaultNs = BuildDistinctList(
            profDefault.Where(IsPureIpDnsServer).Concat(["223.5.5.5", "119.29.29.29"]));
        AddStringSeq(dns, "default-nameserver", defaultNs);
        AddStringSeq(dns, "proxy-server-nameserver", fastDomestic);

        var proxyServerPolicy = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var mergedPolicy = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var (policyKey, servers) in targetedProfPolicy)
        {
            var matchesNode = nodeDomains.Any(d => PolicyKeyMatchesDomain(policyKey, d));
            if (matchesNode)
            {
                var directServers = BuildDistinctList(servers.Select(ForceDirectDetour));
                proxyServerPolicy[policyKey] = directServers;
                mergedPolicy[policyKey] = directServers;
            }
            else
            {
                mergedPolicy[policyKey] = servers;
            }
        }

        if (privateNodeResolvers.Count > 0)
        {
            var unmappedNodeDomains = nodeDomains
                .Where(d => !staticIpHostDomains.Contains(d) &&
                            !targetedProfPolicy.Keys.Any(k => PolicyKeyMatchesDomain(k, d)))
                .ToList();
            const int chunkSize = 16;
            for (var i = 0; i < unmappedNodeDomains.Count; i += chunkSize)
            {
                var chunkKey = string.Join(',', unmappedNodeDomains.Skip(i).Take(chunkSize));
                proxyServerPolicy[chunkKey] = privateNodeResolvers;
                mergedPolicy[chunkKey] = privateNodeResolvers;
            }
        }

        // Pin private DNS server hostnames to domestic direct DNS so they always bootstrap cleanly
        // even if a wildcard suffix policy (e.g. +.vendor.example) would otherwise match them.
        foreach (var privHost in privateResolverHosts)
        {
            if (!staticIpHostDomains.Contains(privHost) &&
                !MatchesStaticHostIpKey(hostIpKeys, privHost) &&
                !mergedPolicy.ContainsKey(privHost))
            {
                mergedPolicy[privHost] = localPolicyList;
            }
        }

        if (proxyServerPolicy.Count > 0)
        {
            var psPolicyNode = new YamlMappingNode();
            foreach (var (k, v) in proxyServerPolicy)
                AddStringSeq(psPolicyNode, k, v);
            dns.Add("proxy-server-nameserver-policy", psPolicyNode);
        }

        AddStringSeq(dns, "direct-nameserver", s.EnableTun ? fastDomestic : systemAndDomestic);

        if (hasGeoData)
        {
            if (!mergedPolicy.ContainsKey("geosite:cn,private"))
                mergedPolicy["geosite:cn,private"] = localPolicyList;
            if (!mergedPolicy.ContainsKey("geosite:gfw,geolocation-!cn"))
                mergedPolicy["geosite:gfw,geolocation-!cn"] = remoteResolvers;
        }
        if (mergedPolicy.Count > 0)
        {
            var policy = new YamlMappingNode();
            foreach (var (k, v) in mergedPolicy)
                AddStringSeq(policy, k, v);
            dns.Add("nameserver-policy", policy);
        }

        AddStringSeq(dns, "nameserver", localPolicyList);
        AddStringSeq(dns, "fallback", remoteResolvers);

        var fallbackFilter = new YamlMappingNode();
        AddScalar(fallbackFilter, "geoip", hasGeoData);
        if (hasGeoData)
            AddScalar(fallbackFilter, "geoip-code", "CN");
        AddStringSeq(fallbackFilter, "ipcidr", ["240.0.0.0/4", "0.0.0.0/32"]);
        dns.Add("fallback-filter", fallbackFilter);

        return dns;
    }

    private static (List<string> NodeDomains, HashSet<string> StaticIpHostDomains, List<string> HostIpKeys)
        CollectNodeDomainsAndHostMappings(
            IReadOnlyList<ProxyNode> activeNodes,
            IReadOnlyDictionary<string, List<string>>? profileHosts)
    {
        var seedDomains = new List<string>();
        var seedSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in activeNodes)
        {
            var domain = NormalizeDomainToken(node.Server);
            if (!string.IsNullOrEmpty(domain) && seedSeen.Add(domain))
                seedDomains.Add(domain);
        }

        var hostIpKeys = new List<string>();
        var hostAliases = new List<(string Pattern, string Target)>();
        var exactAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (profileHosts is { Count: > 0 })
        {
            foreach (var (rawKey, rawVals) in profileHosts)
            {
                if (string.IsNullOrWhiteSpace(rawKey) || rawVals is not { Count: > 0 })
                    continue;
                var keyNorm = rawKey.Trim().TrimEnd('.').ToLowerInvariant();
                if (string.IsNullOrEmpty(keyNorm) || keyNorm.IndexOfAny(['\r', '\n']) >= 0)
                    continue;

                var hasIp = rawVals.Any(static v =>
                    !string.IsNullOrWhiteSpace(v) &&
                    IPAddress.TryParse(v.Trim().Trim('[', ']'), out _));
                if (hasIp)
                {
                    hostIpKeys.Add(keyNorm);
                }
                else
                {
                    var target = rawVals
                        .Select(NormalizeDomainToken)
                        .FirstOrDefault(static t => !string.IsNullOrEmpty(t));
                    if (!string.IsNullOrEmpty(target) && !string.Equals(target, keyNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        if (keyNorm.Contains('*') || keyNorm.StartsWith("+.", StringComparison.Ordinal) || keyNorm.StartsWith('.'))
                            hostAliases.Add((keyNorm, target));
                        else
                            exactAliases.TryAdd(keyNorm, target);
                    }
                }
            }
        }

        var nodeDomains = new List<string>();
        var nodeDomainSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var staticIpHostDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var seed in seedDomains)
        {
            var cur = seed;
            var chain = new List<string>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var resolvedToStaticIp = false;

            for (var hop = 0; hop < 6; hop++)
            {
                if (!visited.Add(cur))
                    break;
                chain.Add(cur);
                if (nodeDomainSet.Add(cur))
                    nodeDomains.Add(cur);

                if (MatchesStaticHostIpKey(hostIpKeys, cur))
                {
                    resolvedToStaticIp = true;
                    break;
                }

                string? next = null;
                if (exactAliases.TryGetValue(cur, out var exactNext))
                {
                    next = exactNext;
                }
                else
                {
                    foreach (var (pat, target) in hostAliases)
                    {
                        if (WildcardDomainMatch(pat, cur))
                        {
                            next = target;
                            break;
                        }
                    }
                }

                if (string.IsNullOrEmpty(next) || string.Equals(next, cur, StringComparison.OrdinalIgnoreCase))
                    break;
                cur = next;
            }

            if (resolvedToStaticIp)
            {
                foreach (var d in chain)
                    staticIpHostDomains.Add(d);
            }
        }

        return (nodeDomains, staticIpHostDomains, hostIpKeys);
    }

    private static bool MatchesStaticHostIpKey(List<string> hostIpKeys, string domain)
    {
        foreach (var pat in hostIpKeys)
        {
            if (WildcardDomainMatch(pat, domain))
                return true;
        }
        return false;
    }

    private static string? NormalizeDomainToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(s) || s.Length > 253) return null;
        if (s.IndexOfAny([' ', '\t', '\r', '\n', '/', ':']) >= 0) return null;
        var bare = s.Trim('[', ']');
        if (IPAddress.TryParse(bare, out _)) return null;
        return s;
    }

    private static (string Host, int? Port) ParseDnsServerEndpoint(string server)
    {
        if (string.IsNullOrWhiteSpace(server)) return ("", null);
        var basePart = server.Trim();
        var hashIdx = basePart.IndexOf('#');
        if (hashIdx >= 0) basePart = basePart[..hashIdx].Trim();
        if (basePart.Equals("system", StringComparison.OrdinalIgnoreCase) ||
            basePart.StartsWith("dhcp://", StringComparison.OrdinalIgnoreCase))
            return (basePart.ToLowerInvariant(), null);

        var host = basePart;
        int? port = null;
        if (basePart.Contains("://", StringComparison.Ordinal))
        {
            if (Uri.TryCreate(basePart, UriKind.Absolute, out var uri))
            {
                host = uri.Host;
                port = uri.IsDefaultPort ? null : uri.Port;
            }
        }
        else if (basePart.StartsWith('['))
        {
            var close = basePart.IndexOf(']');
            if (close > 1)
            {
                host = basePart[1..close];
                if (close + 2 < basePart.Length && basePart[close + 1] == ':' &&
                    int.TryParse(basePart[(close + 2)..], NumberStyles.None, CultureInfo.InvariantCulture, out var p))
                    port = p;
            }
        }
        else if (basePart.Count(static c => c == ':') == 1)
        {
            var colon = basePart.IndexOf(':');
            host = basePart[..colon];
            if (int.TryParse(basePart[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var p))
                port = p;
        }
        return (host.Trim().Trim('[', ']').TrimEnd('.').ToLowerInvariant(), port);
    }

    private static string ExtractDnsServerHost(string server) => ParseDnsServerEndpoint(server).Host;

    private static bool IsPureIpDnsServer(string server)
    {
        var host = ExtractDnsServerHost(server);
        return !string.IsNullOrEmpty(host) && IPAddress.TryParse(host, out _);
    }

    private static bool IsWellKnownDomesticDnsServer(string server)
    {
        var host = ExtractDnsServerHost(server);
        return !string.IsNullOrEmpty(host) && WellKnownDomesticDnsHosts.Contains(host);
    }

    private static bool IsWellKnownPublicDnsServer(string server)
    {
        var host = ExtractDnsServerHost(server);
        if (string.IsNullOrEmpty(host) || host == "system" || host.StartsWith("dhcp://", StringComparison.OrdinalIgnoreCase))
            return true;
        return WellKnownDomesticDnsHosts.Contains(host) || WellKnownForeignPublicDnsHosts.Contains(host);
    }

    private static string ForceDirectDetour(string server)
    {
        if (string.IsNullOrWhiteSpace(server)) return server;
        var trimmed = server.Trim();
        if (trimmed.Equals("system", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("dhcp://", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        var hashIdx = trimmed.IndexOf('#');
        if (hashIdx < 0)
            return WithDetourIfUnset(trimmed, "DIRECT");

        var basePart = trimmed[..hashIdx].Trim();
        var frag = trimmed[(hashIdx + 1)..].Trim();
        var optionParts = frag
            .Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static p => p.Contains('='))
            .ToList();

        var directBase = WithDetourIfUnset(basePart, "DIRECT");
        return optionParts.Count > 0
            ? $"{directBase}&{string.Join('&', optionParts)}"
            : directBase;
    }

    private static bool IsExplicitTargetedPolicyPart(string part)
    {
        if (string.IsNullOrWhiteSpace(part)) return false;
        var p = part.Trim().ToLowerInvariant();
        if (p.StartsWith("geosite:", StringComparison.Ordinal) ||
            p.StartsWith("rule-set:", StringComparison.Ordinal))
            return false;
        return p is not ("*" or "+*" or ".*" or "+.*");
    }

    private static bool PolicyKeyMatchesDomain(string policyKey, string domain)
    {
        foreach (var rawPart in policyKey.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (IsExplicitTargetedPolicyPart(rawPart) && WildcardDomainMatch(rawPart, domain))
                return true;
        }
        return false;
    }

    private static bool WildcardDomainMatch(string pattern, string domain)
    {
        var p = pattern.AsSpan().Trim().TrimEnd('.');
        var d = domain.AsSpan().Trim().TrimEnd('.');
        if (p.IsEmpty || d.IsEmpty) return false;
        if (p.Equals(d, StringComparison.OrdinalIgnoreCase)) return true;

        if (p.StartsWith("+.") || p.StartsWith("*."))
        {
            var suffix = p[2..];
            return (p[0] == '+' && d.Equals(suffix, StringComparison.OrdinalIgnoreCase)) ||
                   (d.Length > suffix.Length && d.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && d[d.Length - suffix.Length - 1] == '.');
        }
        if (p[0] == '.')
        {
            var suffix = p[1..];
            return d.Length > suffix.Length && d.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && d[d.Length - suffix.Length - 1] == '.';
        }
        return p.Contains('*') && MatchWildcardNoDot(p, d);
    }

    private static bool MatchWildcardNoDot(ReadOnlySpan<char> p, ReadOnlySpan<char> d)
    {
        int pi = 0, di = 0, starIdx = -1, matchIdx = 0;
        while (di < d.Length)
        {
            if (pi < p.Length && char.ToUpperInvariant(p[pi]) == char.ToUpperInvariant(d[di]))
            {
                pi++;
                di++;
            }
            else if (pi < p.Length && p[pi] == '*')
            {
                starIdx = pi++;
                matchIdx = di;
            }
            else if (starIdx >= 0 && d[matchIdx] != '.')
            {
                pi = starIdx + 1;
                di = ++matchIdx;
            }
            else
            {
                return false;
            }
        }
        while (pi < p.Length && p[pi] == '*') pi++;
        return pi == p.Length;
    }

    private static int? ExtractListenPort(string? listen)
    {
        if (string.IsNullOrWhiteSpace(listen)) return null;
        var s = listen.Trim();
        var lastColon = s.LastIndexOf(':');
        if (lastColon < 0 || lastColon == s.Length - 1) return null;
        return int.TryParse(s[(lastColon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535
            ? port
            : null;
    }

    private static List<string> SanitizeProfileDnsList(
        IEnumerable<string>? rawList,
        int? profileListenPort,
        bool enableTun,
        bool proxyDnsDetour,
        Dictionary<string, string> effectiveOverrides,
        HashSet<string> availableTargets)
    {
        if (rawList == null) return [];
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in rawList)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var entry = raw.Trim();
            if (entry.Length > 1024 || entry.IndexOfAny(['\r', '\n']) >= 0)
                continue;
            if (enableTun && entry.Equals("system", StringComparison.OrdinalIgnoreCase))
                continue;
            if (IsLoopbackSelfDnsTarget(entry, profileListenPort))
                continue;

            var normalized = NormalizeDnsDetourFragment(entry, proxyDnsDetour, effectiveOverrides, availableTargets);
            if (!string.IsNullOrEmpty(normalized) && seen.Add(normalized))
                result.Add(normalized);
        }
        return result;
    }

    private static bool IsLoopbackSelfDnsTarget(string server, int? profileListenPort)
    {
        var (host, port) = ParseDnsServerEndpoint(server);

        // Always block Fake-IP / RFC2544 TUN addresses as upstream DNS servers
        if (host.StartsWith("198.18.", StringComparison.Ordinal) || host.StartsWith("198.19.", StringComparison.Ordinal))
            return true;

        var isLoopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                         host.Equals("::1", StringComparison.Ordinal) ||
                         host.StartsWith("127.", StringComparison.Ordinal);
        if (!isLoopback)
            return false;

        // Strip loopback DNS entries targeting the profile's own dns.listen port or port 53 (prevents deadlock when Dart does not bind profile listen)
        return port is null or 53 || (profileListenPort.HasValue && port.Value == profileListenPort.Value);
    }

    private static string NormalizeDnsDetourFragment(
        string entry,
        bool proxyDnsDetour,
        Dictionary<string, string> effectiveOverrides,
        HashSet<string> availableTargets)
    {
        var hashIdx = entry.IndexOf('#');
        if (hashIdx < 0) return entry;

        var basePart = entry[..hashIdx].Trim();
        if (string.IsNullOrEmpty(basePart)) return "";
        var frag = entry[(hashIdx + 1)..].Trim();
        if (string.IsNullOrEmpty(frag)) return basePart;

        var parts = frag.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return basePart;

        // If first fragment token has '=', all tokens are DNS options (e.g. #h3=true&ecs=...)
        if (parts[0].Contains('='))
            return $"{basePart}#{string.Join('&', parts)}";

        var mapped = MapRuleTarget(parts[0], effectiveOverrides, availableTargets);
        if (string.Equals(mapped, AppConstants.ProxyGroup, StringComparison.Ordinal))
            mapped = proxyDnsDetour ? AppConstants.GlobalGroup : "DIRECT";
        var restOptions = parts.Skip(1).ToList();

        // Keep explicit DIRECT / REJECT / GLOBAL or safe ASCII group names; avoid emoji/space fragments in DNS URIs
        if (mapped is "DIRECT" or "REJECT" or AppConstants.GlobalGroup ||
            (availableTargets.Contains(mapped) && mapped.All(static c => c > 0x20 && c < 0x7F)))
        {
            var all = new List<string> { mapped };
            all.AddRange(restOptions);
            return $"{basePart}#{string.Join('&', all)}";
        }

        return restOptions.Count > 0 ? $"{basePart}#{string.Join('&', restOptions)}" : basePart;
    }

    private static List<string> SanitizeFakeIpFilterList(
        IEnumerable<string>? rawList,
        bool hasGeoData,
        HashSet<string> availableRuleProviders)
    {
        if (rawList == null) return [];
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawList)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var item = raw.Trim();
            if (item.Length > 512 || item.IndexOfAny(['\r', '\n']) >= 0)
                continue;
            if (!hasGeoData && item.StartsWith("geosite:", StringComparison.OrdinalIgnoreCase))
                continue;
            if (item.StartsWith("rule-set:", StringComparison.OrdinalIgnoreCase))
            {
                var providerName = item["rule-set:".Length..].Trim();
                if (!availableRuleProviders.Contains(providerName))
                    continue;
            }
            if (seen.Add(item))
                list.Add(item);
        }
        return list;
    }

    private static Dictionary<string, List<string>> SanitizeProfileNameserverPolicy(
        IReadOnlyDictionary<string, List<string>>? rawPolicy,
        int? profileListenPort,
        bool enableTun,
        bool proxyDnsDetour,
        bool hasGeoData,
        HashSet<string> availableRuleProviders,
        Dictionary<string, string> effectiveOverrides,
        HashSet<string> availableTargets)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (rawPolicy == null) return result;

        foreach (var (rawKey, rawServers) in rawPolicy)
        {
            if (string.IsNullOrWhiteSpace(rawKey)) continue;
            var keyParts = rawKey.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var keptParts = new List<string>(keyParts.Length);
            foreach (var kp in keyParts)
            {
                if (!hasGeoData && kp.StartsWith("geosite:", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (kp.StartsWith("rule-set:", StringComparison.OrdinalIgnoreCase))
                {
                    var rpName = kp["rule-set:".Length..].Trim();
                    if (!availableRuleProviders.Contains(rpName))
                        continue;
                }
                keptParts.Add(kp);
            }
            if (keptParts.Count == 0) continue;

            var servers = SanitizeProfileDnsList(rawServers, profileListenPort, enableTun, proxyDnsDetour, effectiveOverrides, availableTargets);
            if (servers.Count > 0)
                result[string.Join(',', keptParts)] = servers;
        }
        return result;
    }

    private static List<string> BuildDistinctList(IEnumerable<string> items)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var raw in items)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var trimmed = raw.Trim();
            if (seen.Add(trimmed))
                list.Add(trimmed);
        }
        return list;
    }

    private static string WithDetourIfUnset(string server, string detour)
    {
        if (string.IsNullOrWhiteSpace(server) ||
            server.Contains('#') ||
            server.Equals("system", StringComparison.OrdinalIgnoreCase) ||
            server.StartsWith("dhcp://", StringComparison.OrdinalIgnoreCase))
        {
            return server;
        }
        if (!server.Contains("://", StringComparison.Ordinal) &&
            !server.StartsWith('[') &&
            server.Count(c => c == ':') > 1)
        {
            return $"[{server}]#{detour}";
        }
        return $"{server}#{detour}";
    }

    private static YamlMappingNode BuildTunMapping(string tunInet4Cidr, bool effectiveIpv6, bool strictRoute, string? tunStack, int tunMtu)
    {
        var tun = new YamlMappingNode();
        AddScalar(tun, "enable", true);
        AddScalar(tun, "device", AppConstants.TunDeviceName);
        // Default to pure userspace TCP/UDP stack (`smoltcp` on Fletch, `gvisor` on Mihomo) to avoid
        // Windows 11 24H2 `tcpip.sys` + WFP Stream Layer (`NETIO!WfpAcquireFastWriteLock`) 0x133 BSODs
        // triggered by double-kernel NAT loopback; allow opt-in `system` via Settings.
        AddScalar(tun, "stack", AppConstants.NormalizeTunStack(tunStack));
        AddScalar(tun, "mtu", AppConstants.NormalizeTunMtu(tunMtu));
        AddStringSeq(tun, "inet4-address", [tunInet4Cidr]);
        if (effectiveIpv6)
            AddStringSeq(tun, "inet6-address", ["fdfe:dcba:9876::1/126"]);
        AddScalar(tun, "auto-route", true);
        AddScalar(tun, "strict-route", strictRoute);
        AddScalar(tun, "auto-detect-interface", true);
        AddStringSeq(tun, "dns-hijack", ["any:53", "tcp://any:53"]);
        return tun;
    }

    private static bool HasMappingKey(YamlMappingNode map, string key)
    {
        foreach (var kv in map.Children)
        {
            if (kv.Key is YamlScalarNode s && string.Equals(s.Value, key, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool IsRustRegexCompatible(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return true;
        // Rust's regex crate rejects PCRE look-arounds and backreferences
        if (pattern.Contains("(?=", StringComparison.Ordinal) ||
            pattern.Contains("(?!", StringComparison.Ordinal) ||
            pattern.Contains("(?<=", StringComparison.Ordinal) ||
            pattern.Contains("(?<!", StringComparison.Ordinal))
        {
            return false;
        }
        for (var i = 0; i < pattern.Length - 1; i++)
        {
            if (pattern[i] == '\\')
            {
                if (pattern[i + 1] == '\\') { i++; continue; }
                if (pattern[i + 1] is >= '1' and <= '9') return false;
            }
        }
        try
        {
            _ = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryCompileFilterRegex(string? pattern, out Regex? regex)
    {
        regex = null;
        if (string.IsNullOrEmpty(pattern)) return true;
        try
        {
            regex = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static YamlSequenceNode BuildProxyGroupsSequence(
        IReadOnlyList<string> manualProxies,
        IReadOnlyList<string> proxyNames,
        IReadOnlyList<string> smartProxyNames,
        IReadOnlyList<string> fallbackProxyNames,
        IReadOnlyList<string> providerNames,
        IReadOnlyList<string> fallbackProviderNames,
        IReadOnlyList<PolicyGroup> sourceGroups,
        string latencyUrl,
        string smartMode,
        bool kernelSmart,
        bool kernelSmartMode,
        bool isFletch = false)
    {
        var seq = new YamlSequenceNode();

        // 1. 🚀 Proxy
        var mainGroup = new YamlMappingNode();
        AddScalar(mainGroup, "name", AppConstants.ProxyGroup);
        AddScalar(mainGroup, "type", "select");
        AddStringSeq(mainGroup, "proxies", manualProxies);
        if (providerNames.Count > 0) AddStringSeq(mainGroup, "use", providerNames);
        seq.Add(mainGroup);

        // 2. GLOBAL
        var globalGroup = new YamlMappingNode();
        AddScalar(globalGroup, "name", AppConstants.GlobalGroup);
        AddScalar(globalGroup, "type", "select");
        AddStringSeq(globalGroup, "proxies", [AppConstants.ProxyGroup]);
        seq.Add(globalGroup);

        // 3. ♻️ Auto
        var autoGroup = new YamlMappingNode();
        AddScalar(autoGroup, "name", AppConstants.AutoGroup);
        AddScalar(autoGroup, "type", "select");
        if (proxyNames.Count > 0) AddStringSeq(autoGroup, "proxies", proxyNames);
        if (providerNames.Count > 0) AddStringSeq(autoGroup, "use", providerNames);
        seq.Add(autoGroup);

        // 4. 🧠 Smart
        var smartGroup = new YamlMappingNode();
        AddScalar(smartGroup, "name", AppConstants.SmartGroup);
        if (kernelSmart)
        {
            AddScalar(smartGroup, "type", "smart");
            if (smartProxyNames.Count > 0) AddStringSeq(smartGroup, "proxies", smartProxyNames);
            AddScalar(smartGroup, "url", latencyUrl);
            AddScalar(smartGroup, "interval", 60);
            AddScalar(smartGroup, "timeout", 5000);
            AddScalar(smartGroup, "lazy", true);
            if (providerNames.Count > 0) AddStringSeq(smartGroup, "use", providerNames);
            if (kernelSmartMode) AddScalar(smartGroup, "mode", smartMode);
        }
        else
        {
            AddScalar(smartGroup, "type", "select");
            if (smartProxyNames.Count > 0) AddStringSeq(smartGroup, "proxies", smartProxyNames);
            if (providerNames.Count > 0) AddStringSeq(smartGroup, "use", providerNames);
        }
        seq.Add(smartGroup);

        // 5. 🛟 Fallback
        var fbGroup = new YamlMappingNode();
        AddScalar(fbGroup, "name", AppConstants.FallbackGroup);
        AddScalar(fbGroup, "type", "fallback");
        if (fallbackProxyNames.Count > 0) AddStringSeq(fbGroup, "proxies", fallbackProxyNames);
        if (fallbackProviderNames.Count > 0) AddStringSeq(fbGroup, "use", fallbackProviderNames);
        AddScalar(fbGroup, "url", latencyUrl);
        AddScalar(fbGroup, "interval", 60);
        AddScalar(fbGroup, "timeout", 5000);
        AddScalar(fbGroup, "max-failed-times", 2);
        AddScalar(fbGroup, "lazy", true);
        seq.Add(fbGroup);

        // 6. Source Policy Groups
        foreach (var sg in sourceGroups)
        {
            var gMap = new YamlMappingNode();
            AddScalar(gMap, "name", sg.Name);
            AddScalar(gMap, "type", sg.Type);

            var filterValid = TryCompileFilterRegex(sg.Filter, out var filterRegex);
            var excludeValid = TryCompileFilterRegex(sg.ExcludeFilter, out var excludeRegex);
            var emitFilter = !string.IsNullOrEmpty(sg.Filter) && filterValid;
            var emitExclude = !string.IsNullOrEmpty(sg.ExcludeFilter) && excludeValid;
            var needCSharpFilterExpansion = isFletch &&
                ((!string.IsNullOrEmpty(sg.Filter) && !IsRustRegexCompatible(sg.Filter)) ||
                 (!string.IsNullOrEmpty(sg.ExcludeFilter) && !IsRustRegexCompatible(sg.ExcludeFilter)));

            var mappedMembers = new List<string>(sg.Members.Count + 3);
            var seenMembers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in sg.Members)
            {
                var mapped = m switch
                {
                    "direct" => "DIRECT",
                    "reject" => "REJECT",
                    _ => m
                };
                if (seenMembers.Add(mapped))
                    mappedMembers.Add(mapped);
            }

            var includeAllExpanded = false;
            if (needCSharpFilterExpansion)
            {
                var candidates = new List<string>(mappedMembers);
                if (sg.IncludeAll == true || sg.IncludeAllProxies == true)
                {
                    var candSet = candidates.ToHashSet(StringComparer.Ordinal);
                    foreach (var p in proxyNames)
                    {
                        if (candSet.Add(p)) candidates.Add(p);
                    }
                    includeAllExpanded = true;
                }

                var evaluated = new List<string>(candidates.Count);
                foreach (var c in candidates)
                {
                    try
                    {
                        if (filterRegex != null && !filterRegex.IsMatch(c))
                            continue;
                        if (excludeRegex != null && excludeRegex.IsMatch(c))
                            continue;
                        evaluated.Add(c);
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        evaluated.Add(c);
                    }
                }
                mappedMembers = evaluated;
                seenMembers = mappedMembers.ToHashSet(StringComparer.Ordinal);
                if (mappedMembers.Count == 0 && sg.Providers is not { Count: > 0 } && sg.IncludeAllProviders != true)
                {
                    mappedMembers.Add(AppConstants.AutoGroup);
                    seenMembers.Add(AppConstants.AutoGroup);
                }
                emitFilter = false;
                emitExclude = false;
            }

            // For select policy groups, ensure 🚀 Proxy / DIRECT / REJECT are always present as live-switchable
            // targets so switching between Outbound / Proxy / Direct / Reject takes effect via REST API without restarting the core.
            if (sg.Type == "select")
            {
                foreach (var sentinel in new[] { AppConstants.ProxyGroup, "DIRECT", "REJECT" })
                {
                    if (seenMembers.Add(sentinel))
                        mappedMembers.Add(sentinel);
                }
            }
            if (mappedMembers.Count > 0)
                AddStringSeq(gMap, "proxies", mappedMembers);

            if (sg.Providers is { Count: > 0 }) AddStringSeq(gMap, "use", sg.Providers);
            if (!includeAllExpanded && sg.IncludeAll == true) AddScalar(gMap, "include-all", true);
            if (!includeAllExpanded && sg.IncludeAllProxies == true) AddScalar(gMap, "include-all-proxies", true);
            if ((includeAllExpanded && sg.IncludeAll == true && providerNames.Count > 0) || sg.IncludeAllProviders == true)
                AddScalar(gMap, "include-all-providers", true);
            if (emitFilter) AddScalar(gMap, "filter", sg.Filter!);
            if (emitExclude) AddScalar(gMap, "exclude-filter", sg.ExcludeFilter!);
            if (!string.IsNullOrEmpty(sg.ExcludeType)) AddScalar(gMap, "exclude-type", sg.ExcludeType);
            if (!string.IsNullOrEmpty(sg.ExpectedStatus)) AddScalar(gMap, "expected-status", sg.ExpectedStatus);
            if (!string.IsNullOrEmpty(sg.EmptyFallback)) AddScalar(gMap, "empty-fallback", sg.EmptyFallback);
            if (sg.DisableUdp == true) AddScalar(gMap, "disable-udp", true);
            if (sg.Hidden == true) AddScalar(gMap, "hidden", true);
            if (!string.IsNullOrEmpty(sg.Icon)) AddScalar(gMap, "icon", sg.Icon);

            if (sg.Type != "select")
            {
                AddScalar(gMap, "url", string.IsNullOrEmpty(sg.Url) ? latencyUrl : sg.Url);
                AddScalar(gMap, "interval", sg.Interval ?? 60);
                AddScalar(gMap, "timeout", sg.Timeout ?? 5000);
                AddScalar(gMap, "lazy", sg.Lazy ?? true);
                if (sg.MaxFailedTimes.HasValue) AddScalar(gMap, "max-failed-times", sg.MaxFailedTimes.Value);
                if (sg.Type == "url-test" && sg.Tolerance.HasValue) AddScalar(gMap, "tolerance", sg.Tolerance.Value);
                if (sg.Type == "load-balance" && !string.IsNullOrEmpty(sg.Strategy)) AddScalar(gMap, "strategy", sg.Strategy);
            }
            seq.Add(gMap);
        }

        return seq;
    }

    private static (List<string> Rules, bool HasProcessRules) AssembleRules(
        AppSettings settings,
        bool hasGeoData,
        IReadOnlyList<string> extraRules,
        IReadOnlyList<string> clashRules,
        Dictionary<string, string> effectiveOverrides,
        HashSet<string> availableRuleProviders,
        HashSet<string> availableTargets)
    {
        if (settings.ClashMode == "block")
            return (["MATCH,REJECT"], false);

        var rules = new List<string>(AppConstants.PrivateLanRules.Length + extraRules.Count + clashRules.Count + 4);
        rules.AddRange(AppConstants.PrivateLanRules);
        var hasProcessRules = false;

        foreach (var raw in extraRules)
        {
            var converted = ConvertClashRuleLine(raw, effectiveOverrides, availableRuleProviders, availableTargets, hasGeoData, ref hasProcessRules);
            if (converted != null && !converted.StartsWith("MATCH,", StringComparison.OrdinalIgnoreCase))
                rules.Add(converted);
        }

        if (settings.BlockQuic && hasGeoData)
        {
            const string quicRule = "AND,((NETWORK,UDP),(DST-PORT,443),(NOT,((GEOSITE,cn)))),REJECT";
            if (!rules.Contains(quicRule, StringComparer.OrdinalIgnoreCase))
                rules.Add(quicRule);
        }

        var finalRule = $"MATCH,{AppConstants.ProxyGroup}";
        if (settings.UseBuiltinRules || clashRules.Count == 0)
        {
            if (hasGeoData)
            {
                rules.Add("GEOSITE,category-ads-all,REJECT");
                rules.Add("GEOSITE,cn,DIRECT");
                rules.Add("GEOIP,CN,DIRECT");
            }
            rules.Add(finalRule);
            return (rules, hasProcessRules);
        }

        foreach (var raw in clashRules)
        {
            var converted = ConvertClashRuleLine(raw, effectiveOverrides, availableRuleProviders, availableTargets, hasGeoData, ref hasProcessRules);
            if (converted == null) continue;
            if (converted.StartsWith("MATCH,", StringComparison.OrdinalIgnoreCase))
                finalRule = converted;
            else
                rules.Add(converted);
        }

        rules.Add(finalRule);
        return (rules, hasProcessRules);
    }

    public static bool TrySplitClashRule(
        string raw,
        out string type,
        out string payload,
        out string target,
        out string[] extras)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            type = "";
            payload = "";
            target = "";
            extras = [];
            return false;
        }
        return TrySplitClashRule(raw.AsSpan(), out type, out payload, out target, out extras);
    }

    internal static bool TrySplitClashRule(
        ReadOnlySpan<char> raw,
        out string type,
        out string payload,
        out string target,
        out string[] extras)
    {
        type = "";
        payload = "";
        target = "";
        extras = [];

        var text = raw.Trim();
        if (text.IsEmpty) return false;
        var firstComma = text.IndexOf(',');
        if (firstComma <= 0) return false;

        var typeSpan = text[..firstComma].Trim();
        if (typeSpan.IsEmpty) return false;
        type = NormalizeKnownRuleType(typeSpan);

        var rest = text[(firstComma + 1)..].Trim();
        if (type is "MATCH" or "FINAL")
        {
            var nextComma = rest.IndexOf(',');
            var targetSpan = (nextComma >= 0 ? rest[..nextComma] : rest).Trim();
            if (targetSpan.IsEmpty) return false;
            target = targetSpan.ToString();
            extras = nextComma >= 0 ? ParseExtraTokens(rest[(nextComma + 1)..]) : [];
            return true;
        }

        if (type is "AND" or "OR" or "NOT")
        {
            if (rest.IsEmpty || rest[0] != '(') return false;
            var depth = 0;
            var closeIdx = -1;
            for (var i = 0; i < rest.Length; i++)
            {
                if (rest[i] == '(') depth++;
                else if (rest[i] == ')')
                {
                    depth--;
                    if (depth == 0)
                    {
                        closeIdx = i;
                        break;
                    }
                }
            }
            if (closeIdx <= 0) return false;
            payload = rest[..(closeIdx + 1)].Trim().ToString();
            var tail = rest[(closeIdx + 1)..].TrimStart();
            if (tail.IsEmpty || tail[0] != ',') return false;
            var afterComma = tail[1..];
            var nextComma = afterComma.IndexOf(',');
            var targetSpan = (nextComma >= 0 ? afterComma[..nextComma] : afterComma).Trim();
            if (targetSpan.IsEmpty) return false;
            target = targetSpan.ToString();
            extras = nextComma >= 0 ? ParseExtraTokens(afterComma[(nextComma + 1)..]) : [];
            return true;
        }

        if (type.EndsWith("-REGEX", StringComparison.Ordinal))
        {
            // Regex payloads can legitimately contain commas (e.g. quantifiers `{1,3}`), so parse target & options from the right.
            var working = rest;
            List<string>? trailingExtras = null;
            while (true)
            {
                var lastComma = working.LastIndexOf(',');
                if (lastComma <= 0)
                    return false;
                var tailTok = working[(lastComma + 1)..].Trim();
                if (IsKnownRuleOption(tailTok))
                {
                    trailingExtras ??= new List<string>(2);
                    trailingExtras.Add(tailTok.ToString());
                    working = working[..lastComma].TrimEnd();
                    continue;
                }
                if (tailTok.IsEmpty)
                    return false;
                var regexPayload = working[..lastComma].Trim();
                if (regexPayload.IsEmpty)
                    return false;
                payload = regexPayload.ToString();
                target = tailTok.ToString();
                if (trailingExtras != null)
                {
                    trailingExtras.Reverse();
                    extras = [.. trailingExtras];
                }
                return true;
            }
        }

        var secondComma = rest.IndexOf(',');
        if (secondComma <= 0) return false;
        var payloadSpan = rest[..secondComma].Trim();
        if (payloadSpan.IsEmpty) return false;

        var afterPayload = rest[(secondComma + 1)..];
        var thirdComma = afterPayload.IndexOf(',');
        var rawTargetSpan = (thirdComma >= 0 ? afterPayload[..thirdComma] : afterPayload).Trim();
        if (rawTargetSpan.IsEmpty) return false;

        payload = payloadSpan.ToString();
        target = rawTargetSpan.ToString();
        extras = thirdComma >= 0 ? ParseExtraTokens(afterPayload[(thirdComma + 1)..]) : [];
        return true;
    }

    private static bool IsKnownRuleOption(ReadOnlySpan<char> token) =>
        token.Equals("no-resolve", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("src", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("pre-matching", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeKnownRuleType(ReadOnlySpan<char> span)
    {
        if (span.Equals("DOMAIN-SUFFIX", StringComparison.OrdinalIgnoreCase)) return "DOMAIN-SUFFIX";
        if (span.Equals("DOMAIN", StringComparison.OrdinalIgnoreCase)) return "DOMAIN";
        if (span.Equals("DOMAIN-KEYWORD", StringComparison.OrdinalIgnoreCase)) return "DOMAIN-KEYWORD";
        if (span.Equals("DOMAIN-WILDCARD", StringComparison.OrdinalIgnoreCase)) return "DOMAIN-WILDCARD";
        if (span.Equals("DOMAIN-REGEX", StringComparison.OrdinalIgnoreCase)) return "DOMAIN-REGEX";
        if (span.Equals("IP-CIDR", StringComparison.OrdinalIgnoreCase)) return "IP-CIDR";
        if (span.Equals("IP-CIDR6", StringComparison.OrdinalIgnoreCase)) return "IP-CIDR6";
        if (span.Equals("IP-ASN", StringComparison.OrdinalIgnoreCase)) return "IP-ASN";
        if (span.Equals("SRC-IP-ASN", StringComparison.OrdinalIgnoreCase)) return "SRC-IP-ASN";
        if (span.Equals("GEOIP", StringComparison.OrdinalIgnoreCase)) return "GEOIP";
        if (span.Equals("GEOSITE", StringComparison.OrdinalIgnoreCase)) return "GEOSITE";
        if (span.Equals("PROCESS-NAME", StringComparison.OrdinalIgnoreCase)) return "PROCESS-NAME";
        if (span.Equals("RULE-SET", StringComparison.OrdinalIgnoreCase)) return "RULE-SET";
        if (span.Equals("MATCH", StringComparison.OrdinalIgnoreCase)) return "MATCH";
        if (span.Equals("FINAL", StringComparison.OrdinalIgnoreCase)) return "FINAL";
        if (span.Equals("AND", StringComparison.OrdinalIgnoreCase)) return "AND";
        if (span.Equals("OR", StringComparison.OrdinalIgnoreCase)) return "OR";
        if (span.Equals("NOT", StringComparison.OrdinalIgnoreCase)) return "NOT";
        if (span.Equals("DST-PORT", StringComparison.OrdinalIgnoreCase)) return "DST-PORT";
        if (span.Equals("SRC-IP-CIDR", StringComparison.OrdinalIgnoreCase)) return "SRC-IP-CIDR";
        if (span.Equals("SRC-PORT", StringComparison.OrdinalIgnoreCase)) return "SRC-PORT";
        if (span.Equals("NETWORK", StringComparison.OrdinalIgnoreCase)) return "NETWORK";
        return span.ToString().ToUpperInvariant();
    }

    private static string[] ParseExtraTokens(ReadOnlySpan<char> tail)
    {
        var trimmed = tail.Trim();
        if (trimmed.IsEmpty) return [];

        var comma = trimmed.IndexOf(',');
        if (comma < 0)
            return [trimmed.ToString()];

        List<string>? list = null;
        foreach (var range in trimmed.Split(','))
        {
            var token = trimmed[range].Trim();
            if (!token.IsEmpty)
            {
                list ??= new List<string>(2);
                list.Add(token.ToString());
            }
        }
        return list == null ? [] : [.. list];
    }

    private static bool ValidateLogicalPayload(
        string logicalType,
        ReadOnlySpan<char> payload,
        HashSet<string>? availableRuleProviders,
        bool hasGeoData,
        int depth = 0)
    {
        if (depth > 8 || payload.Length < 2 || payload[0] != '(' || payload[^1] != ')')
            return false;

        var inner = payload[1..^1].Trim();
        if (inner.IsEmpty) return false;

        var childCount = 0;
        var i = 0;
        while (i < inner.Length)
        {
            while (i < inner.Length && (inner[i] == ',' || char.IsWhiteSpace(inner[i]))) i++;
            if (i >= inner.Length) break;
            if (inner[i] != '(') return false;

            var d = 0;
            var j = i;
            for (; j < inner.Length; j++)
            {
                if (inner[j] == '(') d++;
                else if (inner[j] == ')')
                {
                    d--;
                    if (d == 0) { j++; break; }
                }
            }
            if (d != 0) return false;
            var child = inner[(i + 1)..(j - 1)].Trim();
            if (child.IsEmpty) return false;
            childCount++;
            if (logicalType == "NOT" && childCount > 1) return false;

            var comma = child.IndexOf(',');
            if (comma <= 0) return false;
            var subTypeSpan = child[..comma].Trim();
            var subRest = child[(comma + 1)..].Trim();
            if (subTypeSpan.IsEmpty || subRest.IsEmpty)
                return false;

            var subType = NormalizeKnownRuleType(subTypeSpan);
            if (subType is "AND" or "OR" or "NOT")
            {
                if (!ValidateLogicalPayload(subType, subRest, availableRuleProviders, hasGeoData, depth + 1))
                    return false;
            }
            else
            {
                var subComma = subRest.IndexOf(',');
                var subPayload = (subComma >= 0 ? subRest[..subComma] : subRest).Trim();
                if (subPayload.IsEmpty) return false;
                if (subType == "RULE-SET" && availableRuleProviders != null)
                {
                    var lookup = availableRuleProviders.GetAlternateLookup<ReadOnlySpan<char>>();
                    if (!lookup.Contains(subPayload))
                        return false;
                }
                if (!hasGeoData && subType is "GEOIP" or "GEOSITE" or "SRC-GEOIP" or "IP-ASN" or "SRC-IP-ASN")
                    return false;
            }

            i = j;
        }

        if (childCount == 0) return false;
        if (logicalType == "NOT" && childCount != 1) return false;
        return true;
    }

    private static string? ConvertClashRuleLine(
        string raw,
        Dictionary<string, string> overrides,
        HashSet<string> availableRuleProviders,
        HashSet<string> availableTargets,
        bool hasGeoData,
        ref bool hasProcessRules)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.AsSpan().Trim();
        var firstComma = text.IndexOf(',');
        if (firstComma <= 0) return null;

        var typeSpan = text[..firstComma].Trim();
        if (typeSpan.IsEmpty) return null;
        var type = NormalizeKnownRuleType(typeSpan);

        if (!hasGeoData && type is "GEOIP" or "GEOSITE" or "SRC-GEOIP" or "IP-ASN" or "SRC-IP-ASN")
            return null;

        // Zero-allocation fast path for common non-logical, non-regex 3-part/4-part rules (99%+ of 50k rule lists).
        if (type is not ("MATCH" or "FINAL" or "AND" or "OR" or "NOT") && !type.EndsWith("-REGEX", StringComparison.Ordinal))
        {
            var rest = text[(firstComma + 1)..];
            var secondComma = rest.IndexOf(',');
            if (secondComma <= 0) return null;
            var payloadSpan = rest[..secondComma].Trim();
            if (payloadSpan.IsEmpty) return null;

            if (type == "RULE-SET" && !availableRuleProviders.GetAlternateLookup<ReadOnlySpan<char>>().Contains(payloadSpan))
                return null;

            if (!hasProcessRules && type.StartsWith("PROCESS-", StringComparison.Ordinal))
                hasProcessRules = true;

            var afterPayload = rest[(secondComma + 1)..];
            var thirdComma = afterPayload.IndexOf(',');
            var rawTargetSpan = (thirdComma >= 0 ? afterPayload[..thirdComma] : afterPayload).Trim();
            if (rawTargetSpan.IsEmpty) return null;

            var mappedTarget = MapRuleTargetSpan(rawTargetSpan, overrides, availableTargets);
            // If input already matches canonical form with zero target/whitespace changes, return raw with 0 allocations!
            if (text.Length == raw.Length &&
                typeSpan.SequenceEqual(type.AsSpan()) &&
                rawTargetSpan.SequenceEqual(mappedTarget.AsSpan()) &&
                payloadSpan.Length == secondComma &&
                (thirdComma < 0 ? rawTargetSpan.Length == afterPayload.Length : !afterPayload[(thirdComma + 1)..].Contains(' ')))
            {
                return raw;
            }

            if (thirdComma < 0)
                return $"{type},{payloadSpan},{mappedTarget}";

            var extras = ParseExtraTokens(afterPayload[(thirdComma + 1)..]);
            return extras.Length > 0
                ? $"{type},{payloadSpan},{mappedTarget},{string.Join(',', extras)}"
                : $"{type},{payloadSpan},{mappedTarget}";
        }

        if (!TrySplitClashRule(text, out type, out var payload, out var rawTarget, out var extrasFull))
            return null;

        if (type is "MATCH" or "FINAL")
            return $"MATCH,{MapRuleTarget(rawTarget, overrides, availableTargets)}";

        if (type is "AND" or "OR" or "NOT")
        {
            if (!ValidateLogicalPayload(type, payload, availableRuleProviders, hasGeoData))
                return null;
            if (!hasProcessRules &&
                (payload.Contains("PROCESS-NAME", StringComparison.OrdinalIgnoreCase) ||
                 payload.Contains("PROCESS-PATH", StringComparison.OrdinalIgnoreCase)))
                hasProcessRules = true;
            return $"{type},{payload},{MapRuleTarget(rawTarget, overrides, availableTargets)}";
        }

        if (!hasProcessRules && type.StartsWith("PROCESS-", StringComparison.Ordinal))
            hasProcessRules = true;

        var mapped = MapRuleTarget(rawTarget, overrides, availableTargets);
        return extrasFull.Length > 0
            ? $"{type},{payload},{mapped},{string.Join(',', extrasFull)}"
            : $"{type},{payload},{mapped}";
    }

    private static string MapRuleTargetSpan(
        ReadOnlySpan<char> rawTarget,
        Dictionary<string, string> overrides,
        HashSet<string> availableTargets)
    {
        var t = rawTarget.Trim();
        if (t.Equals("DIRECT", StringComparison.OrdinalIgnoreCase)) return "DIRECT";
        if (t.Equals("REJECT", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("REJECT-DROP", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("BLOCK", StringComparison.OrdinalIgnoreCase))
            return "REJECT";

        if (overrides.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(t, out var ov))
        {
            return ov switch
            {
                "direct" => "DIRECT",
                "reject" => "REJECT",
                "proxy" => AppConstants.ProxyGroup,
                _ => availableTargets.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(t, out var kept) ? kept : AppConstants.ProxyGroup
            };
        }

        return availableTargets.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(t, out var matched) ? matched : AppConstants.ProxyGroup;
    }

    private static string MapRuleTarget(
        string rawTarget,
        Dictionary<string, string> overrides,
        HashSet<string> availableTargets) =>
        MapRuleTargetSpan(rawTarget.AsSpan(), overrides, availableTargets);

    public static Dictionary<string, string> BuildEffectiveOverrides(
        IReadOnlyList<PolicyGroup> preparedGroups,
        IReadOnlyDictionary<string, string>? overrides)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var g in preparedGroups)
        {
            var inferred = PolicyGroupNormalizer.InferRuleGroupMode(g);
            if (inferred != "source")
                dict[g.Name] = inferred;
        }
        if (overrides == null) return dict;
        foreach (var g in preparedGroups)
        {
            if (overrides.TryGetValue(g.Name, out var mode) && mode is "source" or "proxy" or "direct" or "reject")
                dict[g.Name] = mode;
        }
        return dict;
    }

    private static Dictionary<string, RuleProviderDef> NormalizeRuleProviders(
        IReadOnlyDictionary<string, RuleProviderDef> input,
        Dictionary<string, string> overrides,
        HashSet<string> availableTargets)
    {
        var outMap = new Dictionary<string, RuleProviderDef>(StringComparer.Ordinal);
        foreach (var (name, p) in input)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 256 || name.IndexOfAny(['\r', '\n', ',']) >= 0)
                continue;
            if (!p.Type.Equals("http", StringComparison.OrdinalIgnoreCase))
                continue;
            var behavior = p.Behavior.ToLowerInvariant();
            var format = p.Format.ToLowerInvariant();
            if (!ValidRuleBehaviors.Contains(behavior) || !ValidRuleFormats.Contains(format))
                continue;
            if (format == "mrs" && behavior == "classical")
                continue;
            if (!Uri.TryCreate(p.Url.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }
            string? mappedProxy = null;
            if (!string.IsNullOrWhiteSpace(p.Proxy))
                mappedProxy = MapRuleTarget(p.Proxy, overrides, availableTargets);
            outMap[name] = new RuleProviderDef
            {
                Type = "http",
                Behavior = behavior,
                Url = p.Url.Trim(),
                Format = format,
                Interval = p.Interval is > 0 ? p.Interval : null,
                Path = ProxyProviderValidator.SafeProviderPath(p.Path),
                Proxy = mappedProxy
            };
        }
        return outMap;
    }

    private static YamlMappingNode? NodeToClashProxyMap(ProxyNode n)
    {
        if (string.IsNullOrWhiteSpace(n.Server) || n.Port is < 1 or > 65535)
            return null;

        if (n.RawProxy is { Count: > 0 })
        {
            var cloned = JsonDictionaryToYamlMapping(n.RawProxy, stripEmptyTopLevel: true);
            var rawType = n.RawProxy.TryGetValue("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(typeEl.GetString())
                ? typeEl.GetString()!
                : n.Type;
            var normType = NormalizeProxyType(n);
            if (!SupportedMihomoProxyTypes.Contains(normType))
                return null;
            if (string.Equals(rawType.Trim(), "https", StringComparison.OrdinalIgnoreCase))
                SetScalar(cloned, "tls", true);

            SetScalar(cloned, "type", normType);
            SetScalar(cloned, "name", n.Name);
            SetScalar(cloned, "server", n.Server);
            SetScalar(cloned, "port", n.Port);
            EnsureRealityClientFingerprint(cloned);
            return cloned;
        }

        var map = new YamlMappingNode();
        AddScalar(map, "name", n.Name);
        AddScalar(map, "server", n.Server);
        AddScalar(map, "port", n.Port);

        switch (n.Type.ToLowerInvariant())
        {
            case "ss":
                AddScalar(map, "type", "ss");
                AddNonEmpty(map, "cipher", n.Cipher);
                AddNonEmpty(map, "password", n.Password);
                AddNonEmpty(map, "plugin", n.Plugin);
                if (n.PluginOpts is { Count: > 0 })
                    map.Add("plugin-opts", JsonDictionaryToYamlMapping(n.PluginOpts));
                AddOptBool(map, "udp", n.Udp);
                break;

            case "vmess":
                AddScalar(map, "type", "vmess");
                AddNonEmpty(map, "uuid", n.Uuid);
                AddScalar(map, "alterId", n.AlterId ?? 0);
                AddScalar(map, "cipher", string.IsNullOrEmpty(n.Cipher) ? "auto" : n.Cipher);
                AddScalar(map, "network", string.IsNullOrEmpty(n.Network) ? "tcp" : n.Network);
                AddScalar(map, "tls", n.Tls == true);
                AddCommonTlsFields(map, n, "servername", includeFp: true);
                AddTransportOpts(map, n);
                AddOptBool(map, "udp", n.Udp);
                break;

            case "vless":
                AddScalar(map, "type", "vless");
                AddNonEmpty(map, "uuid", n.Uuid);
                AddNonEmpty(map, "flow", n.Flow);
                AddScalar(map, "network", string.IsNullOrEmpty(n.Network) ? "tcp" : n.Network);
                AddScalar(map, "tls", n.Tls == true);
                AddCommonTlsFields(map, n, "servername", includeFp: true);
                if (n.Reality != null && (!string.IsNullOrEmpty(n.Reality.PublicKey) || !string.IsNullOrEmpty(n.Reality.ShortId)))
                {
                    var rMap = new YamlMappingNode();
                    AddNonEmpty(rMap, "public-key", n.Reality.PublicKey);
                    AddNonEmpty(rMap, "short-id", n.Reality.ShortId);
                    map.Add("reality-opts", rMap);
                }
                AddTransportOpts(map, n);
                AddOptBool(map, "udp", n.Udp);
                break;

            case "trojan":
                AddScalar(map, "type", "trojan");
                AddNonEmpty(map, "password", n.Password);
                AddCommonTlsFields(map, n, "sni", includeFp: true);
                AddScalar(map, "network", string.IsNullOrEmpty(n.Network) ? "tcp" : n.Network);
                AddTransportOpts(map, n);
                AddOptBool(map, "udp", n.Udp);
                break;

            case "hysteria2":
                AddScalar(map, "type", "hysteria2");
                AddNonEmpty(map, "password", n.Password);
                AddNonEmpty(map, "obfs", n.Obfs);
                AddNonEmpty(map, "obfs-password", n.ObfsPassword);
                AddCommonTlsFields(map, n, "sni", includeFp: false);
                AddNonEmpty(map, "up", n.Up);
                AddNonEmpty(map, "down", n.Down);
                break;

            case "hysteria":
                AddScalar(map, "type", "hysteria");
                AddNonEmpty(map, "auth-str", n.AuthStr);
                AddNonEmpty(map, "obfs", n.Obfs);
                AddCommonTlsFields(map, n, "sni", includeFp: false);
                AddNonEmpty(map, "up", n.Up);
                AddNonEmpty(map, "down", n.Down);
                break;

            case "anytls":
                AddScalar(map, "type", "anytls");
                AddNonEmpty(map, "password", n.Password);
                AddCommonTlsFields(map, n, "sni", includeFp: true);
                if (PolicyGroupNormalizer.ParseDurationSeconds(n.IdleCheck) is { } idleCheckSec)
                    AddScalar(map, "idle-session-check-interval", idleCheckSec);
                if (PolicyGroupNormalizer.ParseDurationSeconds(n.IdleTimeout) is { } idleTimeoutSec)
                    AddScalar(map, "idle-session-timeout", idleTimeoutSec);
                if (n.MinIdleSession.HasValue) AddScalar(map, "min-idle-session", n.MinIdleSession.Value);
                AddOptBool(map, "udp", n.Udp);
                break;

            case "tuic":
                AddScalar(map, "type", "tuic");
                AddNonEmpty(map, "uuid", n.Uuid);
                AddNonEmpty(map, "password", n.Password);
                AddScalar(map, "congestion-controller", string.IsNullOrEmpty(n.CongestionControl) ? "bbr" : n.CongestionControl);
                AddScalar(map, "udp-relay-mode", string.IsNullOrEmpty(n.UdpRelayMode) ? "native" : n.UdpRelayMode);
                AddCommonTlsFields(map, n, "sni", includeFp: false);
                break;

            case "socks" or "socks5":
                AddScalar(map, "type", "socks5");
                AddNonEmpty(map, "username", n.Username);
                AddNonEmpty(map, "password", n.Password);
                AddOptBool(map, "udp", n.Udp);
                break;

            case "http" or "https":
                AddScalar(map, "type", "http");
                AddNonEmpty(map, "username", n.Username);
                AddNonEmpty(map, "password", n.Password);
                AddOptBool(map, "tls", n.Type.Equals("https", StringComparison.OrdinalIgnoreCase) || n.Tls == true ? true : n.Tls);
                AddNonEmpty(map, "sni", n.Servername);
                AddOptBool(map, "skip-cert-verify", n.SkipCertVerify);
                break;

            default:
                return null;
        }

        EnsureRealityClientFingerprint(map);
        return map;
    }

    private static void AddCommonTlsFields(YamlMappingNode map, ProxyNode n, string sniKey, bool includeFp)
    {
        AddNonEmpty(map, sniKey, n.Servername);
        if (n.Alpn is { Count: > 0 }) AddStringSeq(map, "alpn", n.Alpn);
        if (includeFp) AddNonEmpty(map, "client-fingerprint", n.ClientFingerprint);
        AddOptBool(map, "skip-cert-verify", n.SkipCertVerify);
    }

    private static void EnsureRealityClientFingerprint(YamlMappingNode map)
    {
        // REALITY strictly requires a uTLS client-fingerprint; keep ordinary TLS nodes untouched unless specified by the subscription.
        if (!map.Children.ContainsKey(new YamlScalarNode("reality-opts")))
            return;

        var fpKey = new YamlScalarNode("client-fingerprint");
        if (!map.Children.ContainsKey(fpKey))
            AddScalar(map, "client-fingerprint", "chrome");
    }

    private static void AddTransportOpts(YamlMappingNode map, ProxyNode n)
    {
        if (n.WsOpts != null)
        {
            var ws = new YamlMappingNode();
            AddScalar(ws, "path", string.IsNullOrEmpty(n.WsOpts.Path) ? "/" : n.WsOpts.Path);
            if (n.WsOpts.Headers is { Count: > 0 })
            {
                var h = new YamlMappingNode();
                foreach (var kv in n.WsOpts.Headers)
                    AddScalar(h, kv.Key, kv.Value);
                ws.Add("headers", h);
            }
            map.Add("ws-opts", ws);
        }
        if (n.H2Opts != null)
        {
            if (string.Equals(n.Network, "http", StringComparison.OrdinalIgnoreCase))
            {
                var httpOpts = new YamlMappingNode();
                AddStringSeq(httpOpts, "path", [string.IsNullOrEmpty(n.H2Opts.Path) ? "/" : n.H2Opts.Path]);
                if (n.H2Opts.Host is { Count: > 0 })
                {
                    var headers = new YamlMappingNode();
                    AddStringSeq(headers, "Host", n.H2Opts.Host);
                    httpOpts.Add("headers", headers);
                }
                map.Add("http-opts", httpOpts);
            }
            else
            {
                var h2 = new YamlMappingNode();
                AddScalar(h2, "path", string.IsNullOrEmpty(n.H2Opts.Path) ? "/" : n.H2Opts.Path);
                if (n.H2Opts.Host is { Count: > 0 })
                    AddStringSeq(h2, "host", n.H2Opts.Host);
                map.Add("h2-opts", h2);
            }
        }
        if (n.GrpcOpts != null && !string.IsNullOrEmpty(n.GrpcOpts.ServiceName))
        {
            var grpc = new YamlMappingNode();
            AddScalar(grpc, "grpc-service-name", n.GrpcOpts.ServiceName);
            map.Add("grpc-opts", grpc);
        }
    }

    internal static readonly FrozenSet<string> ReservedNodeNamesIgnoreCase =
        AppConstants.ReservedNodeNames.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> YamlSpecialScalars = FrozenSet.ToFrozenSet(
        ["true", "false", "null", "~", "yes", "no", "on", "off", ".inf", "+.inf", "-.inf", ".nan"],
        StringComparer.OrdinalIgnoreCase);

    internal static string AllocateUniqueNodeName(string baseName, HashSet<string> used, Dictionary<string, int> nextSuffix)
    {
        var name = baseName;
        if (ReservedNodeNamesIgnoreCase.Contains(name) || used.Contains(name))
        {
            var suffix = nextSuffix.GetValueOrDefault(baseName, 2);
            while (ReservedNodeNamesIgnoreCase.Contains($"{baseName} {suffix}") || used.Contains($"{baseName} {suffix}"))
                suffix++;
            name = $"{baseName} {suffix}";
            nextSuffix[baseName] = suffix + 1;
        }
        else
        {
            nextSuffix[baseName] = 2;
        }
        used.Add(name);
        return name;
    }

    private static void DeduplicateProxyMaps(List<(ProxyNode Node, YamlMappingNode ProxyMap, string Name)> entries)
    {
        var used = new HashSet<string>(entries.Count, StringComparer.Ordinal);
        var nextSuffix = new Dictionary<string, int>(entries.Count, StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            var baseName = string.IsNullOrWhiteSpace(entries[i].Name) ? "node" : entries[i].Name;
            var name = AllocateUniqueNodeName(baseName, used, nextSuffix);
            SetScalar(entries[i].ProxyMap, "name", name);
            entries[i] = (entries[i].Node, entries[i].ProxyMap, name);
        }
    }

    private static YamlMappingNode JsonDictionaryToYamlMapping(
        IReadOnlyDictionary<string, JsonElement> dict,
        bool stripEmptyTopLevel = false)
    {
        var map = new YamlMappingNode();
        foreach (var (k, v) in dict)
        {
            if (v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            if (stripEmptyTopLevel && v.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(v.GetString()))
                continue;
            map.Add(QuoteIfNeeded(k), JsonElementToYamlNode(v));
        }
        return map;
    }

    private static YamlNode JsonElementToYamlNode(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.True:
                return new YamlScalarNode("true");
            case JsonValueKind.False:
                return new YamlScalarNode("false");
            case JsonValueKind.Number:
                return new YamlScalarNode(el.GetRawText());
            case JsonValueKind.String:
                return QuoteIfNeeded(el.GetString() ?? "");
            case JsonValueKind.Array:
                var seq = new YamlSequenceNode();
                foreach (var item in el.EnumerateArray())
                    seq.Add(JsonElementToYamlNode(item));
                return seq;
            case JsonValueKind.Object:
                var map = new YamlMappingNode();
                foreach (var prop in el.EnumerateObject())
                {
                    if (prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                        continue;
                    map.Add(QuoteIfNeeded(prop.Name), JsonElementToYamlNode(prop.Value));
                }
                return map;
            default:
                return new YamlScalarNode("null");
        }
    }

    private static YamlScalarNode QuoteIfNeeded(string value)
    {
        if (value.Length == 0)
            return new YamlScalarNode(value) { Style = ScalarStyle.SingleQuoted };

        if (value.IndexOfAny(['\r', '\n', '\t']) >= 0)
            return new YamlScalarNode(value) { Style = ScalarStyle.DoubleQuoted };

        var first = value[0];
        if (YamlSpecialScalars.Contains(value) ||
            char.IsWhiteSpace(first) ||
            char.IsWhiteSpace(value[^1]) ||
            char.IsDigit(first) ||
            first is '*' or '&' or '!' or '[' or ']' or '{' or '}' or '%' or '@' or '`' or '|' or '>' or '\'' or '"' or '?' or ',' or '-' or '+' or '.' ||
            value.Contains(':') ||
            value.Contains('#'))
        {
            return new YamlScalarNode(value) { Style = ScalarStyle.SingleQuoted };
        }
        return new YamlScalarNode(value);
    }

    private static void AddScalar(YamlMappingNode map, string key, string value) =>
        map.Add(key, QuoteIfNeeded(value));

    private static void AddScalar(YamlMappingNode map, string key, int value) =>
        map.Add(key, new YamlScalarNode(value.ToString(CultureInfo.InvariantCulture)));

    private static void AddScalar(YamlMappingNode map, string key, bool value) =>
        map.Add(key, new YamlScalarNode(value ? "true" : "false"));

    private static void AddNonEmpty(YamlMappingNode map, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            AddScalar(map, key, value);
    }

    private static void AddOptBool(YamlMappingNode map, string key, bool? value)
    {
        if (value.HasValue)
            AddScalar(map, key, value.Value);
    }

    private static void SetScalar(YamlMappingNode map, string key, string value)
    {
        var keyNode = new YamlScalarNode(key);
        map.Children.Remove(keyNode);
        map.Add(keyNode, QuoteIfNeeded(value));
    }

    private static void SetScalar(YamlMappingNode map, string key, int value)
    {
        var keyNode = new YamlScalarNode(key);
        map.Children.Remove(keyNode);
        map.Add(keyNode, new YamlScalarNode(value.ToString(CultureInfo.InvariantCulture)));
    }

    private static void SetScalar(YamlMappingNode map, string key, bool value)
    {
        var keyNode = new YamlScalarNode(key);
        map.Children.Remove(keyNode);
        map.Add(keyNode, new YamlScalarNode(value ? "true" : "false"));
    }

    private static void AddStringSeq(YamlMappingNode map, string key, IEnumerable<string> items)
    {
        var seq = new YamlSequenceNode();
        foreach (var item in items)
            seq.Add(QuoteIfNeeded(item));
        map.Add(QuoteIfNeeded(key), seq);
    }
}
