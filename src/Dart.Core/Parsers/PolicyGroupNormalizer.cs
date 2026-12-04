using System.Collections.Frozen;
using System.Globalization;
using System.Text.RegularExpressions;
using Dart.Core.Models;

namespace Dart.Core.Parsers;

public static partial class PolicyGroupNormalizer
{
    private static readonly FrozenSet<string> ReservedNames =
        AppConstants.ReservedGroupNames.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> AllowedStrategies =
        FrozenSet.ToFrozenSet(["consistent-hashing", "round-robin", "sticky-sessions"], StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> GenericRoleWords =
        FrozenSet.ToFrozenSet(["proxy", "proxies", "direct", "global", "reject", "reject-drop"], StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)\s*(ms|s|m|h|d)?$", RegexOptions.IgnoreCase)]
    private static partial Regex DurationRegex();

    [GeneratedRegex(
        @"(?:当前流量|剩余流量|已用流量|流量剩余|套餐到期|到期时间|过期时间|距离下次重置|下次重置|最新(?:官网|网址|域名)|备用(?:官网|网址|域名)|更新订阅|官方群组|联系客服|防失联|(?<![a-zA-Z])(?:traffic|expire|expired|remaining)\s*[:：])",
        RegexOptions.IgnoreCase)]
    private static partial Regex InfoPseudoNodeRegex();

    public static bool IsInfoPseudoNodeName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && InfoPseudoNodeRegex().IsMatch(name);

    public static int? ParseDurationSeconds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = DurationRegex().Match(raw.Trim());
        if (!m.Success) return null;
        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) || val <= 0)
            return null;

        var unit = m.Groups[2].Value.ToLowerInvariant();
        var scale = unit switch
        {
            "ms" => 0.001,
            "m" => 60.0,
            "h" => 3600.0,
            "d" => 86400.0,
            _ => 1.0
        };
        var seconds = Math.Max(1.0, Math.Round(val * scale));
        return seconds > int.MaxValue ? int.MaxValue : (int)seconds;
    }

    public static List<PolicyGroup> NormalizePolicyGroups(
        IEnumerable<PolicyGroup> rawGroups,
        IReadOnlyCollection<string> inlineNodeNames,
        IReadOnlyCollection<string> providerNames)
    {
        var nodeSet = inlineNodeNames.ToHashSet(StringComparer.Ordinal);
        var providerSet = providerNames.ToHashSet(StringComparer.Ordinal);
        var seenGroups = new HashSet<string>(StringComparer.Ordinal);
        var groups = new List<PolicyGroup>();

        foreach (var raw in rawGroups.Take(16384))
        {
            if (groups.Count >= 4096) break;
            var name = CleanName(raw.Name);
            if (name == null || ReservedNames.Contains(name) || nodeSet.Contains(name) || !seenGroups.Add(name))
                continue;

            var rawType = (raw.Type ?? "select").Trim().ToLowerInvariant();
            var type = rawType switch
            {
                "select" or "selector" => "select",
                "url-test" or "urltest" => "url-test",
                "fallback" => "fallback",
                "load-balance" => "load-balance",
                _ => null
            };
            if (type == null)
            {
                seenGroups.Remove(name);
                continue;
            }

            var g = new PolicyGroup
            {
                Name = name,
                Type = type,
                Members = raw.Members.Select(CleanName).Where(m => m != null).Select(m => m!).Distinct(StringComparer.Ordinal).Take(10000).ToList(),
                Providers = raw.Providers?.Select(CleanName).Where(p => p != null && providerSet.Contains(p)).Select(p => p!).Distinct(StringComparer.Ordinal).ToList(),
                Default = CleanName(raw.Default),
                Url = BoundStr(raw.Url, 2048),
                Interval = raw.Interval is > 0 ? raw.Interval : null,
                IdleTimeout = raw.IdleTimeout is > 0 ? raw.IdleTimeout : null,
                Timeout = raw.Timeout is > 0 ? raw.Timeout : null,
                Tolerance = raw.Tolerance is >= 0 ? raw.Tolerance : null,
                Lazy = raw.Lazy,
                Interrupt = raw.Interrupt,
                DisableUdp = raw.DisableUdp,
                IncludeAll = raw.IncludeAll,
                IncludeAllProxies = raw.IncludeAllProxies,
                IncludeAllProviders = raw.IncludeAllProviders,
                Hidden = raw.Hidden,
                Filter = BoundStr(raw.Filter, 2048),
                ExcludeFilter = BoundStr(raw.ExcludeFilter, 2048),
                ExcludeType = BoundStr(raw.ExcludeType, 512),
                ExpectedStatus = BoundStr(raw.ExpectedStatus, 128),
                EmptyFallback = CleanName(raw.EmptyFallback),
                Icon = BoundStr(raw.Icon, 2048),
                MaxFailedTimes = raw.MaxFailedTimes is > 0 ? raw.MaxFailedTimes : null,
                Strategy = raw.Strategy != null && AllowedStrategies.Contains(raw.Strategy) ? raw.Strategy.ToLowerInvariant() : null
            };
            groups.Add(g);
        }

        groups = PruneInvalidGroups(groups, nodeSet, providerSet);
        BreakReferenceCycles(groups);
        groups = PruneInvalidGroups(groups, nodeSet, providerSet);

        foreach (var g in groups)
        {
            if (g.Default != null && !g.Members.Contains(g.Default, StringComparer.Ordinal))
                g.Default = null;
            if (g.Providers is { Count: 0 })
                g.Providers = null;
        }

        return groups;
    }

    public static List<PolicyGroup> PrepareSourcePolicyGroups(
        IEnumerable<PolicyGroup> groups,
        IReadOnlyList<string> proxyNames,
        IReadOnlyList<string> providerNames)
    {
        var clones = groups.Select(static g => g.Clone()).ToList();
        return NormalizePolicyGroups(clones, proxyNames, providerNames);
    }

    public static string InferRuleGroupMode(PolicyGroup group)
    {
        var type = (group.Type ?? "select").Trim().ToLowerInvariant();
        if (type is not ("select" or "selector"))
            return "source";

        var candidate = CleanName(group.Default ?? group.Members.FirstOrDefault());
        if (candidate != null)
        {
            var role = SourcePickRole(candidate);
            if (IsBareDirectOutbound(candidate) || role == "direct" || candidate.Contains("直连", StringComparison.Ordinal))
                return "direct";
            if (IsBareRejectOutbound(candidate) || role is "reject" or "reject-drop" ||
                candidate.Contains("拒绝", StringComparison.Ordinal) || candidate.Contains("拦截", StringComparison.Ordinal))
            {
                return "reject";
            }
            if (string.Equals(candidate, AppConstants.ProxyGroup, StringComparison.Ordinal) ||
                role is "proxy" or "proxies" or "global")
            {
                return "proxy";
            }
        }

        // Recognize the subscription's own main proxy selector group (e.g. "Proxies", "Proxy", "🚀 节点选择")
        // so rules referencing it follow Dart's 🚀 Proxy group instead of staying pinned to the first raw/info node.
        var groupRole = SourcePickRole(group.Name);
        if (groupRole is "proxy" or "proxies" or "global" ||
            group.Name.Contains("节点选择", StringComparison.Ordinal) ||
            group.Name.Contains("选择节点", StringComparison.Ordinal) ||
            group.Name.Contains("代理选择", StringComparison.Ordinal) ||
            group.Name.Contains("手动切换", StringComparison.Ordinal) ||
            group.Name.Contains("手动选择", StringComparison.Ordinal))
        {
            return "proxy";
        }

        return "source";
    }

    public static List<PolicyGroup> ApplySourceGroupSelections(
        IReadOnlyList<PolicyGroup> preparedGroups,
        IReadOnlyList<string> proxyNames,
        IReadOnlyDictionary<string, string>? selections)
    {
        var excludedOrInfoCache = new Dictionary<string, bool>(proxyNames.Count + preparedGroups.Count, StringComparer.Ordinal);
        bool IsMemberExcludedOrInfo(string name)
        {
            if (excludedOrInfoCache.TryGetValue(name, out var cached))
                return cached;
            var res = IsExcludedSourcePick(name) || IsInfoPseudoNodeName(name);
            excludedOrInfoCache[name] = res;
            return res;
        }

        var filteredNodes = new List<string>(proxyNames.Count);
        foreach (var n in proxyNames)
        {
            if (!IsMemberExcludedOrInfo(n))
                filteredNodes.Add(n);
        }

        var inferredModes = new Dictionary<string, string>(preparedGroups.Count, StringComparer.Ordinal);
        foreach (var pg in preparedGroups)
            inferredModes[pg.Name] = InferRuleGroupMode(pg);

        string? ResolveSpecialSavedPick(string? pick)
        {
            if (string.IsNullOrWhiteSpace(pick))
                return null;
            if (pick.Equals("direct", StringComparison.OrdinalIgnoreCase))
                return "direct";
            if (pick.Equals("reject", StringComparison.OrdinalIgnoreCase))
                return "reject";
            if (string.Equals(pick, AppConstants.ProxyGroup, StringComparison.Ordinal) ||
                pick.Equals(AppConstants.GlobalGroup, StringComparison.OrdinalIgnoreCase))
            {
                return AppConstants.ProxyGroup;
            }
            if (inferredModes.TryGetValue(pick, out var mode))
            {
                return mode switch
                {
                    "direct" => "direct",
                    "reject" => "reject",
                    "proxy" => AppConstants.ProxyGroup,
                    _ => null
                };
            }
            return null;
        }

        var output = new List<PolicyGroup>(preparedGroups.Count);
        foreach (var src in preparedGroups)
        {
            var g = src.Clone();
            if (g.Type == "select")
            {
                var expanded = new List<string>(3 + g.Members.Count + filteredNodes.Count)
                {
                    AppConstants.AutoGroup,
                    AppConstants.SmartGroup,
                    AppConstants.FallbackGroup
                };
                var seen = new HashSet<string>(expanded.Count + filteredNodes.Count, StringComparer.Ordinal)
                {
                    AppConstants.AutoGroup,
                    AppConstants.SmartGroup,
                    AppConstants.FallbackGroup
                };
                foreach (var m in g.Members)
                {
                    if (!IsMemberExcludedOrInfo(m) && seen.Add(m))
                        expanded.Add(m);
                }
                foreach (var n in filteredNodes)
                {
                    if (seen.Add(n)) expanded.Add(n);
                }

                string chosen;
                var savedPick = selections != null && selections.TryGetValue(g.Name, out var rawPick)
                    ? NormalizeMemberToken(rawPick.Trim())
                    : null;
                var normDefault = g.Default != null ? NormalizeMemberToken(g.Default) : null;
                var normFirst = src.Members.Count > 0 ? NormalizeMemberToken(src.Members[0]) : null;

                if (savedPick != null && seen.Contains(savedPick))
                    chosen = savedPick;
                else if (ResolveSpecialSavedPick(savedPick) is { } specialPick)
                    chosen = specialPick;
                else if (normDefault != null && seen.Contains(normDefault) && !IsMemberExcludedOrInfo(normDefault))
                    chosen = normDefault;
                else if (normFirst != null && seen.Contains(normFirst) && !IsMemberExcludedOrInfo(normFirst))
                    chosen = normFirst;
                else
                    chosen = AppConstants.AutoGroup;

                // Keep natural member order intact; Default records the selected outbound without hoisting it to index 0.
                g.Members = expanded;
                g.Default = chosen;
            }
            output.Add(g);
        }

        return output;
    }

    public static bool IsExcludedSourcePick(string? rawName)
    {
        var name = CleanName(rawName);
        if (name == null) return true;
        if (IsBareDirectOutbound(name) || IsBareRejectOutbound(name)) return true;
        var roleSpan = SourcePickRoleSpan(name.AsSpan());
        if (!roleSpan.IsEmpty && GenericRoleWords.GetAlternateLookup<ReadOnlySpan<char>>().Contains(roleSpan)) return true;
        if (name.Contains("直连", StringComparison.Ordinal)) return true;
        return false;
    }

    private static ReadOnlySpan<char> SourcePickRoleSpan(ReadOnlySpan<char> span)
    {
        var start = 0;
        var end = span.Length - 1;
        while (start <= end && !char.IsLetterOrDigit(span[start])) start++;
        while (end >= start && !char.IsLetterOrDigit(span[end])) end--;
        return start <= end ? span[start..(end + 1)] : [];
    }

    private static string SourcePickRole(string name)
    {
        var cleaned = CleanName(name);
        if (cleaned == null) return "";
        var span = SourcePickRoleSpan(cleaned.AsSpan());
        return span.IsEmpty ? "" : span.ToString().ToLowerInvariant();
    }

    private static bool IsBareDirectOutbound(string name) =>
        name.Equals("direct", StringComparison.OrdinalIgnoreCase);

    private static bool IsBareRejectOutbound(string name) =>
        name.Equals("reject", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("reject-drop", StringComparison.OrdinalIgnoreCase);

    private static List<PolicyGroup> PruneInvalidGroups(
        List<PolicyGroup> groups,
        HashSet<string> nodeSet,
        HashSet<string> providerSet)
    {
        var groupNames = groups.Select(g => g.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var g in groups)
        {
            var nextMembers = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rawM in g.Members)
            {
                var m = NormalizeMemberToken(rawM);
                if (m == g.Name) continue;
                if (m is "direct" or "reject" || nodeSet.Contains(m) || groupNames.Contains(m))
                {
                    if (seen.Add(m)) nextMembers.Add(m);
                }
            }
            g.Members = nextMembers;
            if (g.Providers != null)
                g.Providers = g.Providers.Where(providerSet.Contains).Distinct(StringComparer.Ordinal).ToList();
        }

        var directlyValid = new HashSet<string>(StringComparer.Ordinal);
        var reverseRefs = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var g in groups)
        {
            var hasDirect = (g.Providers is { Count: > 0 }) ||
                            ((g.IncludeAll == true || g.IncludeAllProxies == true) && nodeSet.Count > 0) ||
                            ((g.IncludeAll == true || g.IncludeAllProviders == true) && providerSet.Count > 0) ||
                            g.Members.Any(m => m is "direct" or "reject" || nodeSet.Contains(m));
            if (hasDirect)
                directlyValid.Add(g.Name);

            foreach (var m in g.Members)
            {
                if (!groupNames.Contains(m)) continue;
                if (!reverseRefs.TryGetValue(m, out var parents))
                {
                    parents = [];
                    reverseRefs[m] = parents;
                }
                parents.Add(g.Name);
            }
        }

        var queue = new Queue<string>(directlyValid);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!reverseRefs.TryGetValue(cur, out var parents)) continue;
            foreach (var p in parents)
            {
                if (directlyValid.Add(p))
                    queue.Enqueue(p);
            }
        }

        var validGroups = groups.Where(g => directlyValid.Contains(g.Name)).ToList();
        foreach (var g in validGroups)
        {
            g.Members = g.Members
                .Where(m => m is "direct" or "reject" || nodeSet.Contains(m) || directlyValid.Contains(m))
                .ToList();
        }
        return validGroups;
    }

    private static void BreakReferenceCycles(List<PolicyGroup> groups)
    {
        var byName = groups.ToDictionary(g => g.Name, StringComparer.Ordinal);
        // 0 = unvisited, 1 = active stack, 2 = done
        var state = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var root in groups)
        {
            if (state.GetValueOrDefault(root.Name) != 0) continue;
            DfsRemoveBackEdges(root, byName, state);
        }
    }

    private static void DfsRemoveBackEdges(
        PolicyGroup group,
        Dictionary<string, PolicyGroup> byName,
        Dictionary<string, int> state)
    {
        state[group.Name] = 1;
        var kept = new List<string>(group.Members.Count);
        foreach (var member in group.Members)
        {
            if (!byName.TryGetValue(member, out var child))
            {
                kept.Add(member);
                continue;
            }
            var childState = state.GetValueOrDefault(member);
            if (childState == 1)
            {
                // Back-edge cycle: drop reference
                continue;
            }
            if (childState == 0)
                DfsRemoveBackEdges(child, byName, state);
            kept.Add(member);
        }
        group.Members = kept;
        state[group.Name] = 2;
    }

    private static string NormalizeMemberToken(string m)
    {
        if (m.Equals("direct", StringComparison.OrdinalIgnoreCase)) return "direct";
        if (m.Equals("reject", StringComparison.OrdinalIgnoreCase) ||
            m.Equals("reject-drop", StringComparison.OrdinalIgnoreCase))
            return "reject";
        return m;
    }

    private static string? CleanName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.Length > 256 || s.IndexOfAny(['\r', '\n', ',']) >= 0) return null;
        return s;
    }

    private static string? BoundStr(string? s, int maxLen) =>
        string.IsNullOrWhiteSpace(s) ? null : (s.Trim().Length <= maxLen ? s.Trim() : s.Trim()[..maxLen]);
}
