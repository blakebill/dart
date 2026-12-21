using System.Buffers;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using SC = System.StringComparer;
using static Dart.Core.Runtime.Rt;

namespace Dart.Core.Parsers;

public sealed record QuickRuleMigrationPlan(
    string MatchType, string NormalizedValue, string Target, bool Changed,
    IReadOnlyList<string> RemovedRuleIds, IReadOnlyList<LocalRuleRecord> UpdatedSourceRules,
    LocalRuleRecord TargetRule, bool TargetIsNew);
public sealed record QuickRuleCommitResult(QuickRuleMigrationPlan Plan, long LocalRulesRevision);

public static class LocalRulesEngine {
    public const int MaxRuleLines = 10_000, MaxRuleTextBytes = 1024 * 1024;
    private const StringComparison Ord = StringComparison.Ordinal, Ci = StringComparison.OrdinalIgnoreCase;
    private static readonly SC CiCmp = SC.OrdinalIgnoreCase;
    private static readonly SearchValues<char> BareDomainChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789.-_"),
        AsciiLetters = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");
    public static readonly IReadOnlyDictionary<string, string> StructuredMatchTypes = new Dictionary<string, string>(CiCmp) {
        ["domain"] = "DOMAIN", ["domain_suffix"] = "DOMAIN-SUFFIX", ["domain_keyword"] = "DOMAIN-KEYWORD",
        ["ip_cidr"] = "IP-CIDR", ["ip_asn"] = "IP-ASN", ["process_name"] = "PROCESS-NAME"
    }.ToFrozenDictionary(CiCmp);
    private static readonly FrozenSet<string> SupportedTextRuleTypes = (
        "DOMAIN DOMAIN-SUFFIX DOMAIN-KEYWORD IP-CIDR IP-ASN PROCESS-NAME DOMAIN-REGEX DOMAIN-WILDCARD " +
        "GEOSITE GEOIP SRC-GEOIP IP-CIDR6 SRC-IP-CIDR IP-SUFFIX SRC-IP-SUFFIX SRC-IP-ASN SRC-PORT DST-PORT " +
        "IN-PORT DSCP PROCESS-PATH PROCESS-NAME-REGEX PROCESS-PATH-REGEX PROCESS-NAME-WILDCARD " +
        "PROCESS-PATH-WILDCARD NETWORK UID IN-TYPE IN-USER IN-NAME REMATCH-NAME RULE-SET AND OR NOT MATCH")
        .Split(' ').ToFrozenSet(CiCmp),
        ParamAllowedTypes = "GEOIP IP-CIDR IP-CIDR6 IP-SUFFIX IP-ASN RULE-SET".Split(' ').ToFrozenSet(CiCmp);

    private static void Arg(bool bad, string msg) { if (bad) throw new ArgumentException(msg); }
    private static string NormalizeMatchType(string? matchType) => (matchType ?? "").Trim().ToLowerInvariant();
    public static string NormalizeTarget(string? target) => (target ?? "proxy").Trim().ToLowerInvariant() switch {
        "direct" => "direct", "reject" or "reject-drop" or "block" => "reject", _ => "proxy" };
    public static string ToCoreRuleTarget(string? target) => NormalizeTarget(target) switch {
        "direct" => "DIRECT", "reject" => "REJECT", _ => AppConstants.ProxyGroup };

    public static string NormalizeQuickRuleValue(string matchType, string rawValue) {
        var nm = NormalizeMatchType(matchType);
        return nm switch {
            "domain_suffix" => ConnectionAnalytics.IsDomainHost(rawValue, out var d)
                ? d.ToLowerInvariant() : throw new ArgumentException("Invalid domain name for quick rule."),
            "ip_cidr" => (rawValue ?? "").Trim() is var tip && tip.Contains('/') ? tip
                : ConnectionAnalytics.TryNormalizeIp(tip, out var ip) && ip != null
                    ? $"{ip}/{(ip.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32)}"
                    : throw new ArgumentException("Invalid IP address for quick rule."),
            "process_name" => Path.GetFileName((rawValue ?? "").Trim()) is { Length: > 0 } proc
                ? proc : throw new ArgumentException("Invalid process name for quick rule."),
            _ => throw new ArgumentException($"Unsupported quick rule matchType: {matchType}")
        };
    }
    public static string BuildQuickRuleGroupName(string nm, string nt, bool isEn) {
        var (m, t) = (NormalizeMatchType(nm), NormalizeTarget(nt));
        var tLbl = t switch { "direct" => isEn ? "Direct" : "直连", "reject" => isEn ? "Reject" : "拒绝", _ => isEn ? "Proxy" : "代理" };
        var mLbl = m switch { "domain_suffix" => isEn ? "Domain" : "域名", "ip_cidr" => "IP", _ => isEn ? "Process" : "进程" };
        return isEn ? $"Quick Rules · {mLbl} {tLbl}" : $"快捷规则 · {mLbl}{(m == "ip_cidr" ? " " : "")}{tLbl}";
    }
    public static string FormatQuickRuleSummary(string nm, string nv, string nt, bool isEn) {
        var (m, t) = (NormalizeMatchType(nm), NormalizeTarget(nt));
        Arg(!StructuredMatchTypes.TryGetValue(m, out var ct), $"Unsupported quick rule matchType: {nm}");
        var tLbl = t switch { "direct" => isEn ? "Direct" : "直连", "reject" => isEn ? "Reject" : "拒绝", _ => isEn ? "Proxy" : "代理" };
        return $"{ct}, {nv} → {tLbl}";
    }
    public static QuickRuleMigrationPlan PlanQuickRuleMigration(
        IReadOnlyList<LocalRuleRecord> existing, string matchType, string rawValue, string target, bool isEn = false) {
        var nm = NormalizeMatchType(matchType);
        var nt = NormalizeTarget(target);
        var nv = NormalizeQuickRuleValue(nm, rawValue);
        if (nm == "ip_cidr" && !TryParseCidr(nv, out _))
            throw new ArgumentException($"Invalid IP-CIDR (expected address/prefix): {nv}");
        var list = existing ?? [];
        var (baseId, quickPrefix) = ($"quick-{nm}-{nt}", $"quick-{nm}-{nt}-");
        HashSet<string> usedIds = new(list.Count, CiCmp);
        List<string> removedIds = [];
        List<LocalRuleRecord> updatedSources = [];
        LocalRuleRecord? alreadyGroup = null, exactQuick = null, prefixedQuick = null, firstEnabled = null;
        foreach (var r in list) {
            if (r == null) continue;
            var rid = r.Id ?? "";
            if (rid.Length > 0) usedIds.Add(rid);
            if (!r.Enabled || !string.Equals(r.Mode, "structured", Ci) || !string.Equals(NormalizeMatchType(r.MatchType), nm, Ord))
                continue;
            var vals = r.Values ?? [];
            if (!string.Equals(NormalizeTarget(r.Target), nt, Ord)) {
                if (!vals.Any(v => string.Equals(v, nv, Ci))) continue;
                var clone = r.Clone();
                clone.Values.RemoveAll(v => string.Equals(v, nv, Ci));
                if (clone.Values.All(string.IsNullOrWhiteSpace)) removedIds.Add(rid);
                else { clone.Enabled = true; updatedSources.Add(ValidateAndNormalize(clone)); }
                continue;
            }
            if (alreadyGroup == null && vals.Any(v => string.Equals(v, nv, Ci))) alreadyGroup = r;
            if (exactQuick == null && string.Equals(rid, baseId, Ord)) exactQuick = r;
            else if (prefixedQuick == null && rid.StartsWith(quickPrefix, Ord)) prefixedQuick = r;
            firstEnabled ??= r;
        }
        if (alreadyGroup != null)
            return new(nm, nv, nt, removedIds.Count > 0 || updatedSources.Count > 0,
                removedIds, updatedSources, alreadyGroup.Clone(), false);
        if ((exactQuick ?? prefixedQuick ?? firstEnabled) is { } tgt) {
            var clone = tgt.Clone();
            clone.Values.RemoveAll(v => string.Equals(v, nv, Ci));
            clone.Values.Insert(0, nv);
            return new(nm, nv, nt, true, removedIds, updatedSources, ValidateAndNormalize(clone), false);
        }
        var newId = baseId;
        if (usedIds.Contains(newId)) {
            newId = "";
            for (var n = 2; n <= list.Count + 2; n++)
                if ($"{baseId}-{n}" is var cand && !usedIds.Contains(cand)) { newId = cand; break; }
            if (newId.Length == 0) newId = $"{baseId}-{Guid.NewGuid().ToString("N")[..8]}";
        }
        var created = ValidateAndNormalize(new() {
            Id = newId, Name = BuildQuickRuleGroupName(nm, nt, isEn), Mode = "structured",
            MatchType = nm, Target = nt, Values = [nv], Rules = [], Enabled = true
        });
        return new(nm, nv, nt, true, removedIds, updatedSources, created, true);
    }

    public static LocalRuleRecord ValidateAndNormalize(LocalRuleRecord input) {
        var id = string.IsNullOrWhiteSpace(input.Id) ? Guid.NewGuid().ToString() : input.Id.Trim();
        var name = string.IsNullOrWhiteSpace(input.Name) ? "Local Rule" : input.Name.Trim();
        if (string.Equals(input.Mode, "text", Ci)) {
            var rules = NormalizeTextRules(string.Join('\n', input.Rules ?? []));
            Arg(rules.Count == 0, "At least one valid rule line is required.");
            return new() { Id = id, Name = name, Mode = "text", Rules = rules, Enabled = input.Enabled };
        }
        var matchKey = (input.MatchType ?? "domain_suffix").Trim().ToLowerInvariant();
        Arg(!StructuredMatchTypes.ContainsKey(matchKey), $"Unsupported matchType: {input.MatchType}");
        List<string> values = []; var seen = new HashSet<string>(SC.Ordinal);
        foreach (var rawVal in (input.Values ?? []).Where(static v => !string.IsNullOrEmpty(v))) {
            var span = rawVal.AsSpan();
            foreach (var r in span.SplitAny("\r\n,".AsSpan())) {
                var tok = span[r].Trim(); if (tok.IsEmpty) continue;
                Arg(tok.Length > 1024 || tok.IndexOf('\0') >= 0, "Rule value is invalid or exceeds 1024 characters.");
                if (matchKey == "ip_asn" && !IsValidAsn(tok)) throw new ArgumentException($"Invalid IP-ASN number: {tok.ToString()}");
                if (matchKey == "ip_cidr" && !TryParseCidr(tok, out _))
                    throw new ArgumentException($"Invalid IP-CIDR (expected address/prefix): {tok.ToString()}");
                if (tok.ToString() is var str && seen.Add(str)) values.Add(str);
            }
        }
        Arg(values.Count == 0, "At least one rule value is required.");
        Arg(values.Count > MaxRuleLines, $"Rule values exceed {MaxRuleLines} entries.");
        return new() { Id = id, Name = name, Mode = "structured", MatchType = matchKey, Values = values,
            Target = NormalizeTarget(input.Target), Enabled = input.Enabled };
    }
    public static List<string> NormalizeTextRules(string text) {
        Arg(text.Length > MaxRuleTextBytes, "Rule text exceeds maximum 1 MB limit.");
        List<string> normalized = []; var seen = new HashSet<string>(SC.Ordinal);
        foreach (var rawLine in text.AsSpan().TrimStart('\uFEFF').EnumerateLines()) {
            var line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.IsEmpty || line[0] is '#' or ';' || line.StartsWith("//", Ord)) continue;
            if (line.StartsWith("- ", Ord) || line.StartsWith("+ ", Ord)) line = line[2..].Trim();
            Arg(line.Length > 1024, "Rule line exceeds 1024 characters.");
            if (!CoreConfigBuilder.TrySplitClashRule(line, out var type, out var payload, out var rawTgt, out var rawExtras))
                throw new ArgumentException($"Malformed rule line: {line.ToString()}");
            Arg(!SupportedTextRuleTypes.Contains(type), $"Unsupported rule type: {type}");
            string assembled;
            if (type == "MATCH") {
                Arg(rawExtras.Length > 0, "MATCH rule must have format MATCH,<target>.");
                assembled = $"MATCH,{NormalizeRuleTokenTarget(rawTgt)}";
            }
            else if (type is "AND" or "OR" or "NOT") assembled = $"{type},{payload},{NormalizeRuleTokenTarget(rawTgt)}";
            else {
                if (string.IsNullOrEmpty(payload)) throw new ArgumentException($"Malformed rule line: {line.ToString()}");
                Arg(type is "IP-ASN" or "SRC-IP-ASN" && !IsValidAsn(payload.AsSpan()), $"Invalid ASN number in rule: {payload}");
                List<string>? extras = null;
                foreach (var rawOpt in rawExtras.Where(static o => !string.IsNullOrEmpty(o))) {
                    var opt = rawOpt.ToLowerInvariant();
                    Arg(opt is not ("no-resolve" or "src") || !ParamAllowedTypes.Contains(type),
                        $"Unsupported option '{rawOpt}' on {type} rule.");
                    (extras ??= new(2)).Add(opt);
                }
                assembled = CoreConfigBuilder.FormatClashRule(type, payload, NormalizeRuleTokenTarget(rawTgt), extras);
            }
            if (seen.Add(assembled)) normalized.Add(assembled);
            Arg(normalized.Count > MaxRuleLines, $"Rule count exceeds {MaxRuleLines}.");
        }
        return normalized;
    }
    public static List<string> BuildRuleLines(IEnumerable<LocalRuleRecord> localRules) {
        List<string> output = [];
        foreach (var rule in localRules.Where(static r => r.Enabled)) {
            if (string.Equals(rule.Mode, "text", Ci)) {
                foreach (var line in rule.Rules)
                    if (CoreConfigBuilder.TrySplitClashRule(line, out var type, out var payload, out var rawTgt, out var extras)) {
                        var tgt = rawTgt.Equals("PROXY", Ci) ? AppConstants.ProxyGroup : rawTgt;
                        output.Add(type == "MATCH" ? $"MATCH,{tgt}" : CoreConfigBuilder.FormatClashRule(type, payload, tgt, extras));
                    }
            }
            else if (StructuredMatchTypes.TryGetValue(rule.MatchType, out var ct)) {
                var tgt = ToCoreRuleTarget(rule.Target);
                foreach (var v in rule.Values)
                    if (rule.MatchType != "ip_cidr")
                        output.Add($"{(rule.MatchType == "domain" && v.Contains('*') ? "DOMAIN-WILDCARD" : ct)},{v},{tgt}");
                    else if (TryParseCidr(v, out var v6)) output.Add($"{(v6 ? "IP-CIDR6" : "IP-CIDR")},{v},{tgt}");
            }
        }
        return output;
    }

    public static List<string> RuleListToClashRules(string rawText, string target) {
        static bool EqI(ReadOnlySpan<char> a, string b) => a.Equals(b, Ci);
        var tgt = ToCoreRuleTarget(target);
        List<string>[] b = [[], [], [], [], [], [], []]; // 0:dom 1:sfx 2:wc 3:kw 4:cidr 5:asn 6:proc
        Span<char> kindBuf = stackalloc char[32];
        foreach (var rawLine in (rawText ?? "").AsSpan().TrimStart('\uFEFF').EnumerateLines()) {
            var line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.IsEmpty || line[0] is '#' or ';' || line.StartsWith("//", Ord) || line.SequenceEqual("---") ||
                line.SequenceEqual("...") || line.StartsWith("payload:", Ci) || line.StartsWith("behavior:", Ci) ||
                line.StartsWith("rules:", Ci)) continue;
            if (line[0] == '-') line = line[1..].TrimStart();
            if (line.IndexOf(" #", Ord) is >= 0 and var ci) line = line[..ci].Trim();
            if ((line = line.Trim("'\"").Trim()).IsEmpty) continue;
            if (line.IndexOf(',') is >= 0 and var fc) {
                var after = line[(fc + 1)..]; var sc = after.IndexOf(',');
                var val = (sc >= 0 ? after[..sc] : after).Trim(); if (val.IsEmpty) continue;
                var noRes = false;
                if (sc >= 0) {
                    var tail = after[(sc + 1)..].Trim();
                    if (tail.IndexOf(',') < 0) noRes = EqI(tail, "no-resolve");
                    else foreach (var r in tail.Split(',')) if (EqI(tail[r].Trim(), "no-resolve")) { noRes = true; break; }
                }
                var k = StripSpaces(line[..fc].Trim(), kindBuf); var nr = noRes ? ",no-resolve" : "";
                switch (k.Length) {
                    case 4 when EqI(k, "HOST"): b[0].Add($"DOMAIN,{val},{tgt}"); break;
                    case 6 when EqI(k, "DOMAIN"): b[0].Add($"DOMAIN,{val},{tgt}"); break;
                    case 6 when EqI(k, "IP-ASN") && IsValidAsn(val): b[5].Add($"IP-ASN,{val},{tgt}{nr}"); break;
                    case 7 when EqI(k, "IP-CIDR") && TryParseCidr(val, out var v6):
                        b[4].Add($"{(v6 ? "IP-CIDR6" : "IP-CIDR")},{val},{tgt}{nr}"); break;
                    case 8 when (EqI(k, "IP-CIDR6") || EqI(k, "IP6-CIDR")) && TryParseCidr(val, out var v6):
                        b[4].Add($"{(v6 ? "IP-CIDR6" : "IP-CIDR")},{val},{tgt}{nr}"); break;
                    case 11 when EqI(k, "HOST-SUFFIX"): b[1].Add($"DOMAIN-SUFFIX,{val},{tgt}"); break;
                    case 12 when EqI(k, "HOST-KEYWORD"): b[3].Add($"DOMAIN-KEYWORD,{val},{tgt}"); break;
                    case 12 when EqI(k, "PROCESS-NAME"): b[6].Add($"PROCESS-NAME,{val},{tgt}"); break;
                    case 13 when EqI(k, "DOMAIN-SUFFIX"): b[1].Add($"DOMAIN-SUFFIX,{val},{tgt}"); break;
                    case 14 when EqI(k, "DOMAIN-KEYWORD"): b[3].Add($"DOMAIN-KEYWORD,{val},{tgt}"); break;
                    case 15 when EqI(k, "DOMAIN-WILDCARD"): b[2].Add($"DOMAIN-WILDCARD,{val},{tgt}"); break;
                }
            }
            else if (line.IndexOf(": ", Ord) < 0 || TryParseCidr(line, out _)) {
                if (line.StartsWith("+.", Ord) && IsValidBareDomain(line[2..])) b[1].Add($"DOMAIN-SUFFIX,{line[2..]},{tgt}");
                else if (line[0] == '.' && IsValidBareDomain(line[1..])) b[1].Add($"DOMAIN-SUFFIX,{line[1..]},{tgt}");
                else if (line.IndexOf('*') >= 0) b[2].Add($"DOMAIN-WILDCARD,{line},{tgt}");
                else if (TryParseCidr(line, out var v6)) b[4].Add($"{(v6 ? "IP-CIDR6" : "IP-CIDR")},{line},{tgt}");
                else if (IsValidBareDomain(line)) b[1].Add($"DOMAIN-SUFFIX,{line},{tgt}");
            }
        }
        var res = new List<string>(b.Sum(static l => l.Count)); foreach (var l in b) res.AddRange(l); return res;
    }

    private static bool IsValidBareDomain(ReadOnlySpan<char> s) => s.Length is >= 1 and <= 253 &&
        s[0] is not ('-' or '.') && s[^1] is not ('-' or '.') && !s.ContainsAnyExcept(BareDomainChars) && s.ContainsAny(AsciiLetters);
    private static ReadOnlySpan<char> StripSpaces(ReadOnlySpan<char> src, Span<char> scratch) {
        if (src.IndexOf(' ') < 0) return src;
        if (src.Length > scratch.Length) return src.ToString().Replace(" ", "", Ord);
        var len = 0; foreach (var ch in src) if (ch != ' ') scratch[len++] = ch; return scratch[..len];
    }
    private static bool TryParseCidr(ReadOnlySpan<char> raw, out bool isV6) {
        isV6 = false; var sl = raw.IndexOf('/');
        if (sl <= 0 || sl >= raw.Length - 1) return false;
        ReadOnlySpan<char> ipSpan = raw[..sl], prefSpan = raw[(sl + 1)..];
        if (prefSpan.Length is 0 or > 3 || !int.TryParse(prefSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var prefix))
            return false;
        if (ipSpan.IndexOf(':') < 0 && TryParseStrictIpv4Fast(ipSpan)) return prefix is >= 0 and <= 32;
        if (!IPAddress.TryParse(ipSpan, out var ip)) return false;
        isV6 = ip.AddressFamily == AddressFamily.InterNetworkV6; return prefix >= 0 && prefix <= (isV6 ? 128 : 32);
    }
    private static bool TryParseStrictIpv4Fast(ReadOnlySpan<char> s) {
        if (s.Length is < 7 or > 15) return false;
        int parts = 0, i = 0;
        while (i < s.Length) {
            if (parts == 4) return false;
            int start = i, val = 0;
            while (i < s.Length && s[i] is >= '0' and <= '9') { val = val * 10 + (s[i++] - '0'); if (val > 255) return false; }
            int dlen = i - start; if (dlen == 0 || (dlen > 1 && s[start] == '0')) return false;
            parts++;
            if (i < s.Length) { if (s[i++] != '.' || i == s.Length) return false; }
        }
        return parts == 4;
    }
    private static string NormalizeRuleTokenTarget(string rawTarget) => rawTarget.Trim() switch {
        var t when t.Equals("DIRECT", Ci) => "DIRECT",
        var t when t.Equals("REJECT", Ci) || t.Equals("REJECT-DROP", Ci) || t.Equals("BLOCK", Ci) => "REJECT",
        var t when t.Equals("PROXY", Ci) || t.Equals(AppConstants.ProxyGroup, Ci) => "PROXY",
        _ => throw new ArgumentException($"Unsupported rule target '{rawTarget}'. Use PROXY, DIRECT, or REJECT.") };
    private static bool IsValidAsn(ReadOnlySpan<char> s) => s.Length is >= 1 and <= 10 && !s.ContainsAnyExceptInRange('0', '9') &&
        uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1;
}

/// <summary>
/// Host callbacks for <see cref="RuleService"/> (configured by DartController or standalone tests).
/// Invoked outside AppStore._gate and outside CoreLifecycleLane; RestartCoreIfRunningAsync and CommitMutationAsync
/// acquire CoreLifecycleLane internally, while RecoverRunningCoreAfterRollbackAsync uses a bounded recovery timeout.
/// Caller CancellationTokens (linked with per-ruleset refresh CTS) propagate to fetch/apply hooks; apply failures
/// trigger one store rollback and recovery entry before rethrowing (superseded/shutdown cancellations skip rollback).
/// </summary>
public sealed class RuleServiceHooks {
    internal IMutationServiceHost? Host { get; init; }
    public Func<bool>? IsEnglish { get; init; }
    public Func<bool> IsActiveOrIntended { get; init; } = static () => false;
    public Func<bool> IsShuttingDown { get; init; } = static () => false;
    public Func<int> GetRunningProxyPort { get; init; } = static () => 0;
    public Func<CancellationToken, Task> RestartCoreIfRunningAsync { get; init; } = static _ => Task.CompletedTask;
    public Func<bool, CancellationToken, Task> CommitMutationAsync { get; init; } = static (_, _) => Task.CompletedTask;
    public Func<Exception, string, Task> RecoverRunningCoreAfterRollbackAsync { get; init; } = static (_, _) => Task.CompletedTask;
    public Action<bool>? TrimIfDeepSleep { get; init; }
    public Func<string, string, int, CancellationToken, Task<List<string>>>? FetchRemoteRuleSetAsync { get; init; }
}

public sealed class RuleService(AppStore store, RuleServiceHooks? hooks = null) {
    private readonly AppStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly RuleServiceHooks _hooks = hooks ?? new();
    private readonly Lock _crsRefreshGate = new();
    private readonly Dictionary<string, List<CancellationTokenSource>> _crsRefreshTokens = new(ScOrd);

    private bool IsEn => _hooks.IsEnglish?.Invoke() ?? _hooks.Host?.IsEnglish ?? true;
    private bool ActiveOrIntended => _hooks.IsActiveOrIntended();
    private bool ShuttingDown => _hooks.IsShuttingDown();
    private int RunningProxyPort => _hooks.GetRunningProxyPort();
    private void MarkSavedPendingStartIfStopped() => _hooks.Host?.MarkSavedPendingStartIfStopped();
    private void RaiseStateChanged() => _hooks.Host?.RaiseStateChanged();
    private void TrimIfDeepSleep(bool compact) => _hooks.TrimIfDeepSleep?.Invoke(compact);
    private long BeginTxLog(string op, string? resourceId = null) => _hooks.Host?.BeginTxLog(op, resourceId) ?? 0;
    private void EndTxLog(long txId, string op, OperationResultStatus status, long elapsedMs, string? detail = null) =>
        _hooks.Host?.EndTxLog(txId, op, status, elapsedMs, detail);

    private CancellationTokenSource RegisterCrsRefresh(string id, CancellationToken ct) {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelNow = false;
        lock (_crsRefreshGate) {
            if (ShuttingDown) cancelNow = true;
            else {
                if (!_crsRefreshTokens.TryGetValue(id, out var list)) _crsRefreshTokens[id] = list = [];
                list.Add(cts);
            }
        }
        if (cancelNow) Try(cts.Cancel);
        return cts;
    }
    private void UnregisterCrsRefresh(string id, CancellationTokenSource cts) {
        lock (_crsRefreshGate)
            if (_crsRefreshTokens.TryGetValue(id, out var list) && list.Remove(cts) && list.Count == 0)
                _crsRefreshTokens.Remove(id);
    }
    public void CancelCrsRefreshes(string? id = null) {
        List<CancellationTokenSource>? toCancel = null;
        lock (_crsRefreshGate) {
            if (id != null) {
                if (_crsRefreshTokens.Remove(id, out var list)) toCancel = list;
            } else if (_crsRefreshTokens.Count > 0) {
                toCancel = [];
                foreach (var list in _crsRefreshTokens.Values) toCancel.AddRange(list);
                _crsRefreshTokens.Clear();
            }
        }
        if (toCancel != null) foreach (var cts in toCancel) Try(cts.Cancel);
    }

    public async Task<LocalRuleRecord> SaveLocalRuleAsync(LocalRuleRecord record, CancellationToken ct = default) {
        var prev = HasText(record.Id) ? _store.ListLocalRules().FirstOrDefault(r => Eq(r.Id, record.Id)) : null;
        var saved = _store.SaveLocalRule(record);
        var (epochAfter, revAfter) = (_store.StoreEpoch, _store.LocalRulesRevision);
        if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return saved; }
        try { await CA(_hooks.RestartCoreIfRunningAsync(ct)); return saved; }
        catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (ShuttingDown) { throw; }
        catch (Exception primaryEx) {
            if (_store.StoreEpoch == epochAfter && _store.LocalRulesRevision == revAfter) {
                Try(() => { if (prev != null) _store.SaveLocalRule(prev); else _store.RemoveLocalRule(saved.Id); });
                await CA(_hooks.RecoverRunningCoreAfterRollbackAsync(primaryEx, "local rule change"));
            } else RaiseStateChanged();
            throw;
        }
    }
    public async Task<bool> RemoveLocalRuleAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) return false;
        var prev = _store.ListLocalRules().FirstOrDefault(r => Eq(r.Id, id));
        if (prev == null || !_store.RemoveLocalRule(id)) return false;
        var (epochAfter, revAfter) = (_store.StoreEpoch, _store.LocalRulesRevision);
        if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return true; }
        try { await CA(_hooks.RestartCoreIfRunningAsync(ct)); return true; }
        catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (ShuttingDown) { throw; }
        catch (Exception primaryEx) {
            if (_store.StoreEpoch == epochAfter && _store.LocalRulesRevision == revAfter) {
                Try(() => _store.SaveLocalRule(prev));
                await CA(_hooks.RecoverRunningCoreAfterRollbackAsync(primaryEx, "local rule removal"));
            } else RaiseStateChanged();
            throw;
        }
    }
    public async Task<string> AddQuickLocalRuleAsync(
        string matchType, string rawValue, string target, CancellationToken ct = default) {
        var isEn = IsEn;
        var commit = _store.ApplyQuickLocalRule(matchType, rawValue, target, isEn);
        if (commit.Plan.Changed) await CA(_hooks.CommitMutationAsync(true, ct));
        return LocalRulesEngine.FormatQuickRuleSummary(
            commit.Plan.MatchType, commit.Plan.NormalizedValue, commit.Plan.Target, isEn);
    }

    public async Task<HydratedCustomRuleSet> AddRemoteRuleSetAsync(
        string? name, string url, string target, CancellationToken ct = default) {
        var fetch = _hooks.FetchRemoteRuleSetAsync ?? SubscriptionService.FetchRemoteRuleSetAsync;
        var rules = await CA(fetch(url, target, RunningProxyPort, ct));
        var host = Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) ? u.Host : "Remote Rule";
        var saved = _store.SaveCustomRuleSet(new() {
            Id = Guid.NewGuid().ToString(), Name = Blank(name) ? host : name.Trim(),
            Url = url.Trim(), Target = target, Enabled = true, Rules = rules, UpdatedAt = NowMs()
        });
        await CA(_hooks.CommitMutationAsync(true, ct));
        return saved;
    }
    public async Task<HydratedCustomRuleSet> SaveRemoteRuleSetAsync(HydratedCustomRuleSet crs, CancellationToken ct = default) {
        var prev = HasText(crs.Id) ? _store.GetCustomRuleSet(crs.Id) : null;
        var srcChanged = prev != null && (!Eq((prev.Url ?? "").Trim(), (crs.Url ?? "").Trim())
            || !Eq(LocalRulesEngine.NormalizeTarget(prev.Target), LocalRulesEngine.NormalizeTarget(crs.Target)));
        var saved = _store.SaveCustomRuleSet(crs);
        var epochAfter = _store.StoreEpoch;
        if (srcChanged) CancelCrsRefreshes(saved.Id);
        var affectsRuntime = saved.Enabled || prev?.Enabled == true;
        if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return saved; }
        if (!affectsRuntime) { RaiseStateChanged(); return saved; }
        try { await CA(_hooks.RestartCoreIfRunningAsync(ct)); return saved; }
        catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (ShuttingDown) { throw; }
        catch (Exception primaryEx) {
            var cur = _store.ListCustomRuleSets().FirstOrDefault(c => Eq(c.Id, saved.Id));
            if (_store.StoreEpoch == epochAfter && cur != null && cur.ObjectGeneration == saved.ObjectGeneration
                && cur.MetadataRevision == saved.MetadataRevision && cur.ContentRevision == saved.ContentRevision) {
                Try(() => { if (prev != null) _store.SaveCustomRuleSet(prev); else _store.RemoveCustomRuleSet(saved.Id); });
                await CA(_hooks.RecoverRunningCoreAfterRollbackAsync(primaryEx, "remote rule-set save"));
            } else RaiseStateChanged();
            throw;
        }
    }
    public async Task<bool> RemoveRemoteRuleSetAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) return false;
        var prev = _store.GetCustomRuleSet(id);
        var removed = _store.RemoveCustomRuleSet(id);
        var epochAfter = _store.StoreEpoch;
        CancelCrsRefreshes(id);
        if (!removed) return false;
        if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return true; }
        if (prev?.Enabled != true) { RaiseStateChanged(); return true; }
        try { await CA(_hooks.RestartCoreIfRunningAsync(ct)); return true; }
        catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (ShuttingDown) { throw; }
        catch (Exception primaryEx) {
            if (_store.StoreEpoch == epochAfter && _store.ListCustomRuleSets().All(c => !Eq(c.Id, id))) {
                Try(() => _store.SaveCustomRuleSet(prev));
                await CA(_hooks.RecoverRunningCoreAfterRollbackAsync(primaryEx, "remote rule-set removal"));
            } else RaiseStateChanged();
            throw;
        }
    }
    public async Task RefreshRemoteRuleSetAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) throw new KeyNotFoundException("Rule-set not found.");
        var txId = BeginTxLog("RefreshRemoteRuleSet", id); var sw = Stopwatch.StartNew();
        using var linkedCts = RegisterCrsRefresh(id, ct);
        var rct = linkedCts.Token;
        try {
            if (!_store.TryBeginCustomRuleSetRefresh(id, NowMs(), out var ticket))
                throw new KeyNotFoundException("Rule-set not found.");
            var fetch = _hooks.FetchRemoteRuleSetAsync ?? SubscriptionService.FetchRemoteRuleSetAsync;
            List<string> rules;
            try {
                rules = await CA(fetch(ticket.Url, ticket.Target, RunningProxyPort, rct));
            } catch (OperationCanceledException) when (rct.IsCancellationRequested) {
                throw;
            } catch (Exception err) {
                _store.TryCommitCustomRuleSetRefresh(in ticket, null, err.Message, 0, out _, out _, out _);
                throw;
            }
            if (!_store.TryCommitCustomRuleSetRefresh(in ticket, rules, null, NowMs(),
                out var status, out var prev, out var saved)) {
                throw status switch {
                    RefreshCommitStatus.Deleted or RefreshCommitStatus.Replaced =>
                        new KeyNotFoundException("Rule-set was deleted or replaced during update."),
                    RefreshCommitStatus.SourceChanged or RefreshCommitStatus.ContentSuperseded =>
                        new OperationSupersededException("remote-ruleset-refresh", rct),
                    _ => new InvalidOperationException($"Rule-set refresh commit failed ({status}).")
                };
            }
            try {
                if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); }
                else if (!saved!.Enabled) RaiseStateChanged();
                else {
                    try { await CA(_hooks.RestartCoreIfRunningAsync(rct)); }
                    catch (OperationSupersededException) { throw; }
                    catch (OperationCanceledException) when (ShuttingDown) { throw; }
                    catch (Exception primaryEx) {
                        var rolled = _store.TryRollbackCustomRuleSetContent(
                            id, saved.ObjectGeneration, saved.ContentRevision, prev!, out _);
                        if (rolled) await CA(_hooks.RecoverRunningCoreAfterRollbackAsync(primaryEx, "remote rule-set update"));
                        else RaiseStateChanged();
                        throw;
                    }
                }
            } finally { TrimIfDeepSleep(true); }
            EndTxLog(txId, "RefreshRemoteRuleSet", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
        } catch (OperationSupersededException ex) {
            EndTxLog(txId, "RefreshRemoteRuleSet", OperationResultStatus.Superseded, sw.ElapsedMilliseconds, ex.Message);
            throw;
        } catch (OperationCanceledException ex) {
            EndTxLog(txId, "RefreshRemoteRuleSet", OperationResultStatus.Cancelled, sw.ElapsedMilliseconds, ex.Message);
            throw;
        } catch (Exception ex) {
            EndTxLog(txId, "RefreshRemoteRuleSet",
                ex is OperationRecoveryException ore ? ore.Status : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        } finally { UnregisterCrsRefresh(id, linkedCts); }
    }
}
