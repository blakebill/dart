using System.Buffers;
using System.Collections.Frozen;
using System.Text;
using Dart.Core.Models;
using SC = System.StringComparer;

namespace Dart.Core.Parsers;

public static class PolicyGroupNormalizer {
    private const StringComparison Ord = StringComparison.Ordinal, Ci = StringComparison.OrdinalIgnoreCase;
    private static readonly FrozenSet<string> ReservedNames = AppConstants.ReservedGroupNames.ToFrozenSet(SC.OrdinalIgnoreCase),
        AllowedStrategies = FrozenSet.ToFrozenSet(["consistent-hashing", "round-robin", "sticky-sessions"], SC.OrdinalIgnoreCase);
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> GenericRoleLookup =
        FrozenSet.ToFrozenSet(["proxy", "proxies", "direct", "global", "reject", "reject-drop"], SC.OrdinalIgnoreCase)
            .GetAlternateLookup<ReadOnlySpan<char>>();
    private static readonly SearchValues<char> ChineseInfoTrigger = SearchValues.Create("流到过重官网域订客失");
    private static readonly SearchValues<string> ChineseInfoTokens = SearchValues.Create([
        "当前流量", "剩余流量", "已用流量", "流量剩余", "套餐到期", "到期时间", "过期时间", "距离下次重置", "下次重置",
        "最新官网", "最新网址", "最新域名", "备用官网", "备用网址", "备用域名", "更新订阅", "官方群组", "联系客服", "防失联" ], Ord);
    private static readonly string[] EnglishInfoKeywords = ["traffic", "expired", "expire", "remaining"];
    private static readonly SearchValues<string> PrimaryProxyNameTokens = SearchValues.Create([
        "节点选择", "选择节点", "代理选择", "手动切换", "手动选择", "手工切换", "手工选择", "节点切换", "切换节点",
        "默认代理", "默认节点", "总代理", "主代理", "国外流量", "国际流量", "海外流量", "国外代理", "科学上网", "外网代理",
        "漏网之鱼", "兜底"], Ord);

    public static bool IsInfoPseudoNodeName(string? name) {
        if (string.IsNullOrEmpty(name)) return false;
        var span = name.AsSpan(); var isAscii = Ascii.IsValid(span);
        if (!isAscii && span.ContainsAny(ChineseInfoTrigger) && span.ContainsAny(ChineseInfoTokens)) return true;
        if ((isAscii ? span.IndexOf(':') : span.IndexOfAny(':', '：')) < 0) return false;
        foreach (var kw in EnglishInfoKeywords)
            for (int off = 0, rel; off <= span.Length - kw.Length && (rel = span[off..].IndexOf(kw, Ci)) >= 0; off += rel + 1) {
                var idx = off + rel;
                if (idx == 0 || !char.IsAsciiLetter(span[idx - 1])) {
                    var j = idx + kw.Length; while (j < span.Length && char.IsWhiteSpace(span[j])) j++;
                    if (j < span.Length && span[j] is ':' or '：') return true;
                }
            }
        return false;
    }

    public static int? ParseDurationSeconds(string? raw) => AppConstants.ParseDurationSeconds(raw);

    public static List<PolicyGroup> NormalizePolicyGroups(
        IEnumerable<PolicyGroup> rawGroups, IReadOnlyCollection<string> inlineNodeNames, IReadOnlyCollection<string> providerNames) {
        HashSet<string> nodeSet = inlineNodeNames.ToHashSet(SC.Ordinal), provSet = providerNames.ToHashSet(SC.Ordinal);
        HashSet<string> seen = new(SC.Ordinal); List<PolicyGroup> groups = []; Dictionary<string, int>? relayExpected = null;
        foreach (var raw in rawGroups.Take(16384)) {
            if (groups.Count >= 4096) break;
            var name = CleanName(raw.Name);
            if (name == null || ReservedNames.Contains(name) || nodeSet.Contains(name) || !seen.Add(name)) continue;
            var type = (raw.Type ?? "select").Trim().ToLowerInvariant() switch {
                "select" or "selector" => "select",
                "url-test" or "urltest" => "url-test",
                "fallback" => "fallback",
                "load-balance" => "load-balance",
                "relay" => "relay",
                _ => null
            };
            if (type == null) { seen.Remove(name); continue; }
            var rawCnt = raw.Members.Count;
            var members = raw.Members.Select(CleanName).OfType<string>().Distinct(SC.Ordinal).Take(10000).ToList();
            if (type == "relay") {
                if (rawCnt == 0 || members.Count != rawCnt) { seen.Remove(name); continue; }
                (relayExpected ??= new(SC.Ordinal))[name] = members.Count;
            }
            groups.Add(new() {
                Name = name, Type = type, Members = members,
                Providers = raw.Providers?.Select(CleanName).OfType<string>().Where(provSet.Contains).Distinct(SC.Ordinal).ToList(),
                Default = CleanName(raw.Default), Url = BoundStr(raw.Url, 2048),
                Interval = raw.Interval is > 0 ? raw.Interval : null, Timeout = raw.Timeout is > 0 ? raw.Timeout : null,
                Tolerance = raw.Tolerance is >= 0 ? raw.Tolerance : null, Lazy = raw.Lazy, DisableUdp = raw.DisableUdp,
                IncludeAll = raw.IncludeAll, IncludeAllProxies = raw.IncludeAllProxies, IncludeAllProviders = raw.IncludeAllProviders,
                Hidden = raw.Hidden, Filter = BoundStr(raw.Filter, 2048), ExcludeFilter = BoundStr(raw.ExcludeFilter, 2048),
                ExcludeType = BoundStr(raw.ExcludeType, 512), ExpectedStatus = BoundStr(raw.ExpectedStatus, 128),
                EmptyFallback = CleanName(raw.EmptyFallback), Icon = BoundStr(raw.Icon, 2048),
                MaxFailedTimes = raw.MaxFailedTimes is > 0 ? raw.MaxFailedTimes : null,
                Strategy = raw.Strategy != null && AllowedStrategies.Contains(raw.Strategy)
                    ? raw.Strategy.ToLowerInvariant() : null
            });
        }
        groups = PruneInvalidGroups(groups, nodeSet, provSet, relayExpected); BreakReferenceCycles(groups);
        groups = PruneInvalidGroups(groups, nodeSet, provSet, relayExpected);
        foreach (var g in groups) {
            if (g.Default != null && !g.Members.Contains(g.Default, SC.Ordinal)) g.Default = null;
            if (g.Providers is { Count: 0 }) g.Providers = null;
        }
        return groups;
    }
    public static List<PolicyGroup> PrepareSourcePolicyGroups(
        IEnumerable<PolicyGroup> groups, IReadOnlyList<string> proxyNames, IReadOnlyList<string> providerNames) =>
        NormalizePolicyGroups(groups, proxyNames, providerNames);
    private static string? FirstEffectiveMember(PolicyGroup g) =>
        CleanName(g.Default) is { } d && !IsInfoPseudoNodeName(d) ? d
        : g.Members.Select(CleanName).FirstOrDefault(static m => m != null && !IsInfoPseudoNodeName(m));
    private static bool IsPrimaryProxyGroupName(string name) =>
        SourcePickRole(name) is "proxy" or "proxies" or "global" or "default" or "final"
        || name.AsSpan().ContainsAny(PrimaryProxyNameTokens);

    public static string InferRuleGroupMode(PolicyGroup group) {
        if ((group.Type ?? "select").Trim().ToLowerInvariant() is not ("select" or "selector")) return "source";
        if (FirstEffectiveMember(group) is { } cand) {
            var role = SourcePickRole(cand);
            if (IsBareDirect(cand) || role == "direct" || cand.Contains("直连", Ord)) return "direct";
            if (IsBareReject(cand) || role is "reject" or "reject-drop" || cand.Contains("拒绝", Ord) || cand.Contains("拦截", Ord))
                return "reject";
            if (cand == AppConstants.ProxyGroup || IsPrimaryProxyGroupName(cand)) return "proxy";
        }
        return IsPrimaryProxyGroupName(group.Name) ? "proxy" : "source";
    }

    [ThreadStatic] private static long t_inferRuleGroupModesCallCountForTest;
    internal static long InferRuleGroupModesCallCountForTest => t_inferRuleGroupModesCallCountForTest;

    public static Dictionary<string, string> InferRuleGroupModes(
        IReadOnlyList<PolicyGroup> preparedGroups, IReadOnlyList<string>? clashRules = null, string? profileName = null) {
        t_inferRuleGroupModesCallCountForTest++;
        var modes = new Dictionary<string, string>(preparedGroups.Count, SC.Ordinal);
        if (preparedGroups.Count == 0) return modes;
        var byName = new Dictionary<string, PolicyGroup>(preparedGroups.Count, SC.Ordinal);
        var hasProxy = false;
        foreach (var g in preparedGroups) {
            byName[g.Name] = g;
            var m = InferRuleGroupMode(g);
            modes[g.Name] = m;
            if (m == "proxy") hasProxy = true;
        }
        for (var pass = 0; pass < 4; pass++) {
            var promoted = false;
            foreach (var g in preparedGroups) {
                if (g.Type != "select" || modes[g.Name] != "proxy") continue;
                if (FirstEffectiveMember(g) is { } lead && byName.TryGetValue(lead, out var lg)
                    && lg.Type == "select" && modes[lead] == "source") { modes[lead] = "proxy"; promoted = true; }
            }
            if (!promoted) break;
        }
        if (!hasProxy) {
            string? matchTarget = null;
            if (clashRules is { Count: > 0 }) {
                for (var i = clashRules.Count - 1; i >= 0; i--) {
                    var line = clashRules[i].AsSpan().Trim();
                    var pLen = line.StartsWith("MATCH,", Ci) ? 6 : line.StartsWith("FINAL,", Ci) ? 6 : 0;
                    if (pLen == 0) continue;
                    var rest = line[pLen..].Trim();
                    var c = rest.IndexOf(',');
                    var tgt = (c >= 0 ? rest[..c] : rest).Trim();
                    if (!tgt.IsEmpty && !tgt.Equals("DIRECT", Ci) && !tgt.Equals("REJECT", Ci)
                        && !tgt.Equals("REJECT-DROP", Ci) && !tgt.Equals("BLOCK", Ci)
                        && !tgt.Equals(AppConstants.ProxyGroup, Ci)) { matchTarget = tgt.ToString(); break; }
                }
            }
            var profRole = !string.IsNullOrWhiteSpace(profileName) ? SourcePickRole(profileName) : "";
            if (profRole.Length >= 2 && !GenericRoleLookup.Contains(profRole)) {
                foreach (var g in preparedGroups) {
                    if (g.Type != "select" || modes[g.Name] != "source") continue;
                    var gr = SourcePickRole(g.Name);
                    if (gr.Length >= 2 && (gr.Equals(profRole, Ci) || (profRole.Length >= 3 && gr.Contains(profRole, Ci)))) { modes[g.Name] = "proxy"; hasProxy = true; break; }
                }
            }
            var matchGrp = matchTarget != null && byName.TryGetValue(matchTarget, out var mg) ? mg : null;
            if (!hasProxy) {
                var defRefs = new Dictionary<string, int>(SC.Ordinal);
                var memRefs = new Dictionary<string, int>(SC.Ordinal);
                foreach (var g in preparedGroups) {
                    if (g.Type != "select") continue;
                    if (FirstEffectiveMember(g) is { } lead && byName.ContainsKey(lead) && lead != g.Name)
                        defRefs[lead] = defRefs.GetValueOrDefault(lead) + 1;
                    foreach (var m in g.Members)
                        if (byName.ContainsKey(m) && m != g.Name) memRefs[m] = memRefs.GetValueOrDefault(m) + 1;
                }
                var matchLead = matchGrp?.Type == "select" ? FirstEffectiveMember(matchGrp) : null;
                foreach (var g in preparedGroups) {
                    if (g.Type != "select" || modes[g.Name] != "source") continue;
                    var hasChild = g.Members.Any(byName.ContainsKey);
                    var dr = defRefs.GetValueOrDefault(g.Name);
                    var mr = memRefs.GetValueOrDefault(g.Name);
                    if ((dr >= 1 && (mr >= 2 || hasChild || g.Name == matchTarget || g.Name == matchLead))
                        || (g.Name == matchTarget && hasChild)) { modes[g.Name] = "proxy"; hasProxy = true; break; }
                }
            }
            if (!hasProxy && matchGrp != null && matchGrp.Type is "url-test" or "fallback" or "load-balance"
                && modes.GetValueOrDefault(matchGrp.Name) == "source")
                modes[matchGrp.Name] = "proxy";
        }
        for (var pass = 0; pass < 4; pass++) {
            var changed = false;
            foreach (var g in preparedGroups) {
                if (g.Type != "select" || modes[g.Name] != "source") continue;
                if (FirstEffectiveMember(g) is { } cand && modes.TryGetValue(cand, out var pm)
                    && pm is "direct" or "reject" or "proxy") { modes[g.Name] = pm; changed = true; }
            }
            if (!changed) break;
        }
        return modes;
    }

    public static List<PolicyGroup> ApplySourceGroupSelections(
        IReadOnlyList<PolicyGroup> preparedGroups, IReadOnlyList<string> proxyNames, IReadOnlyDictionary<string, string>? selections,
        IReadOnlySet<string>? transitOnlyGroups = null, IReadOnlySet<string>? chainedNodeNames = null,
        IReadOnlyDictionary<string, string>? inferredModes = null) {
        var excl = new Dictionary<string, bool>(proxyNames.Count + preparedGroups.Count, SC.Ordinal);
        bool IsExcl(string n) => excl.TryGetValue(n, out var c) ? c : excl[n] = IsExcludedSourcePick(n) || IsInfoPseudoNodeName(n);
        var filteredNodes = proxyNames.Where(n => !IsExcl(n)).ToList();
        var inferred = inferredModes ?? InferRuleGroupModes(preparedGroups);
        string? ResolveSpecial(string? p) => string.IsNullOrWhiteSpace(p) ? null
            : p.Equals("direct", Ci) ? "direct" : p.Equals("reject", Ci) ? "reject"
            : p == AppConstants.ProxyGroup || p.Equals(AppConstants.GlobalGroup, Ci) ? AppConstants.ProxyGroup
            : inferred.TryGetValue(p, out var m)
                ? m switch { "direct" => "direct", "reject" => "reject", "proxy" => AppConstants.ProxyGroup, _ => null } : null;
        return preparedGroups.Select(src => {
            var g = src.Clone();
            if (g.Type == "select") {
                var isTr = transitOnlyGroups?.Contains(g.Name) == true;
                bool SkipTr(string m) => isTr && (m == AppConstants.ProxyGroup || chainedNodeNames?.Contains(m) == true);
                string? ClampSp(string? p) => ResolveSpecial(p) is var s && isTr && s == AppConstants.ProxyGroup ? AppConstants.AutoGroup : s;
                List<string> exp = [AppConstants.AutoGroup, AppConstants.SmartGroup, AppConstants.FallbackGroup];
                var seen = new HashSet<string>(exp, SC.Ordinal);
                foreach (var m in g.Members) if (!IsExcl(m) && !SkipTr(m) && seen.Add(m)) exp.Add(m);
                foreach (var n in filteredNodes) if (!SkipTr(n) && seen.Add(n)) exp.Add(n);
                var saved = selections != null && selections.TryGetValue(g.Name, out var rp) ? NormalizeMemberToken(rp.Trim()) : null;
                var def = g.Default != null ? NormalizeMemberToken(g.Default) : null;
                var first = src.Members.Count > 0 ? NormalizeMemberToken(src.Members[0]) : null;
                string? spSaved = ClampSp(saved), spDef = ClampSp(def), spFirst = ClampSp(first);
                // Preserve subscription member natural order; Default records selected outbound without hoisting to index 0.
                g.Members = exp;
                g.Default = saved != null && seen.Contains(saved) ? saved : spSaved != null ? spSaved
                    : def != null && seen.Contains(def) && !IsExcl(def) ? def : spDef != null ? spDef
                    : first != null && seen.Contains(first) && !IsExcl(first) ? first : spFirst != null ? spFirst
                    : AppConstants.AutoGroup;
            }
            return g;
        }).ToList();
    }

    public static bool IsExcludedSourcePick(string? rawName) =>
        CleanName(rawName) is not { } n || IsBareDirect(n) || IsBareReject(n) ||
        (SourcePickRoleSpan(n.AsSpan()) is { IsEmpty: false } r && GenericRoleLookup.Contains(r)) ||
        n.Contains("直连", Ord) || n.Contains("拒绝", Ord) || n.Contains("拦截", Ord);
    private static ReadOnlySpan<char> SourcePickRoleSpan(ReadOnlySpan<char> s) {
        int a = 0, b = s.Length - 1;
        while (a <= b && !char.IsLetterOrDigit(s[a])) a++; while (b >= a && !char.IsLetterOrDigit(s[b])) b--;
        return a <= b ? s[a..(b + 1)] : [];
    }
    private static string SourcePickRole(string name) =>
        CleanName(name) is { } c && SourcePickRoleSpan(c.AsSpan()) is { IsEmpty: false } s ? s.ToString().ToLowerInvariant() : "";
    private static bool IsBareDirect(string n) => n.Equals("direct", Ci);
    private static bool IsBareReject(string n) => n.Equals("reject", Ci) || n.Equals("reject-drop", Ci);
    private static bool IsTerminal(string m, bool hasBackend, HashSet<string> nodes) =>
        m is "direct" or "reject" || nodes.Contains(m) || (hasBackend &&
            m is AppConstants.ProxyGroup or AppConstants.AutoGroup or AppConstants.SmartGroup or AppConstants.FallbackGroup);
    private static bool IsRelayTerminal(string m, bool hasBackend, HashSet<string> nodes) =>
        m is not ("direct" or "reject") && IsTerminal(m, hasBackend, nodes);
    private static List<PolicyGroup> PruneInvalidGroups(
        List<PolicyGroup> groups, HashSet<string> nodes, HashSet<string> providers, Dictionary<string, int>? relayExpected) {
        var hasBackend = nodes.Count > 0 || providers.Count > 0;
        var byName = groups.ToDictionary(static g => g.Name, SC.Ordinal);
        HashSet<string> valid = new(SC.Ordinal); Dictionary<string, List<string>> rev = new(SC.Ordinal);
        bool IsRelayReady(PolicyGroup g) => relayExpected != null && relayExpected.TryGetValue(g.Name, out var exp)
            && g.Members.Count == exp && g.Members.Count > 0
            && g.Members.All(m => IsRelayTerminal(m, hasBackend, nodes) || valid.Contains(m));
        foreach (var g in groups) {
            var isRelay = g.Type == "relay";
            g.Members = g.Members.Select(NormalizeMemberToken).Where(m => m != g.Name
                && ((isRelay ? IsRelayTerminal(m, hasBackend, nodes) : IsTerminal(m, hasBackend, nodes))
                    || byName.ContainsKey(m))).Distinct(SC.Ordinal).ToList();
            if (g.Providers != null) g.Providers = g.Providers.Where(providers.Contains).Distinct(SC.Ordinal).ToList();
            if (isRelay) { if (IsRelayReady(g)) valid.Add(g.Name); } else if (g.Providers is { Count: > 0 } || ((g.IncludeAll == true || g.IncludeAllProxies == true) && nodes.Count > 0) ||
                                                                         ((g.IncludeAll == true || g.IncludeAllProviders == true) && providers.Count > 0) ||
                                                                         g.Members.Any(m => IsTerminal(m, hasBackend, nodes))) valid.Add(g.Name);
            foreach (var m in g.Members) if (byName.ContainsKey(m)) (rev.TryGetValue(m, out var ps) ? ps : rev[m] = []).Add(g.Name);
        }
        var q = new Queue<string>(valid);
        while (q.Count > 0)
            if (rev.TryGetValue(q.Dequeue(), out var ps))
                foreach (var p in ps)
                    if (!valid.Contains(p) && (byName[p].Type != "relay" || IsRelayReady(byName[p]))) { valid.Add(p); q.Enqueue(p); }
        var kept = groups.Where(g => valid.Contains(g.Name)).ToList();
        foreach (var g in kept) {
            var isRelay = g.Type == "relay";
            g.Members = g.Members.Where(m =>
                (isRelay ? IsRelayTerminal(m, hasBackend, nodes) : IsTerminal(m, hasBackend, nodes)) || valid.Contains(m)).ToList();
        }
        return kept;
    }
    private static void BreakReferenceCycles(List<PolicyGroup> groups) {
        var byName = groups.ToDictionary(static g => g.Name, SC.Ordinal); var state = new Dictionary<string, int>(SC.Ordinal);
        void Dfs(PolicyGroup g) {
            state[g.Name] = 1; var kept = new List<string>(g.Members.Count);
            foreach (var m in g.Members) {
                if (!byName.TryGetValue(m, out var ch)) { kept.Add(m); continue; }
                var st = state.GetValueOrDefault(m); if (st == 1) continue; if (st == 0) Dfs(ch); kept.Add(m);
            }
            g.Members = kept; state[g.Name] = 2;
        }
        foreach (var r in groups) if (state.GetValueOrDefault(r.Name) == 0) Dfs(r);
    }

    private static string NormalizeMemberToken(string m) => m.Equals("direct", Ci) ? "direct"
        : m.Equals("reject", Ci) || m.Equals("reject-drop", Ci) ? "reject"
        : m.Equals(AppConstants.ProxyGroup, Ci) || m.Equals(AppConstants.GlobalGroup, Ci) ? AppConstants.ProxyGroup
        : m.Equals(AppConstants.AutoGroup, Ci) ? AppConstants.AutoGroup
        : m.Equals(AppConstants.SmartGroup, Ci) ? AppConstants.SmartGroup
        : m.Equals(AppConstants.FallbackGroup, Ci) ? AppConstants.FallbackGroup : m;
    private static string? CleanName(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) && raw.Trim() is { Length: <= 256 } s && s.IndexOfAny(['\r', '\n', ',']) < 0 ? s : null;
    private static string? BoundStr(string? s, int max) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Trim() is var t && t.Length <= max ? t : t[..max];
}
