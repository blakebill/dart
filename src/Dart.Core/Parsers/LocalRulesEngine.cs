using System.Collections.Frozen;
using System.Globalization;
using Dart.Core.Converter;
using Dart.Core.Models;

namespace Dart.Core.Parsers;

public static class LocalRulesEngine
{
    public const int MaxRuleLines = 10_000;
    public const int MaxRuleTextBytes = 1024 * 1024;

    public static readonly IReadOnlyDictionary<string, string> StructuredMatchTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["domain"] = "DOMAIN",
            ["domain_suffix"] = "DOMAIN-SUFFIX",
            ["domain_keyword"] = "DOMAIN-KEYWORD",
            ["ip_cidr"] = "IP-CIDR",
            ["ip_asn"] = "IP-ASN",
            ["process_name"] = "PROCESS-NAME"
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> SupportedTextRuleTypes = FrozenSet.ToFrozenSet(
    [
        "DOMAIN", "DOMAIN-SUFFIX", "DOMAIN-KEYWORD", "IP-CIDR", "IP-ASN", "PROCESS-NAME",
        "DOMAIN-REGEX", "DOMAIN-WILDCARD", "GEOSITE", "GEOIP", "SRC-GEOIP", "IP-CIDR6",
        "SRC-IP-CIDR", "IP-SUFFIX", "SRC-IP-SUFFIX", "SRC-IP-ASN", "SRC-PORT", "DST-PORT",
        "IN-PORT", "DSCP", "PROCESS-PATH", "PROCESS-NAME-REGEX", "PROCESS-PATH-REGEX",
        "PROCESS-NAME-WILDCARD", "PROCESS-PATH-WILDCARD", "NETWORK", "UID", "IN-TYPE",
        "IN-USER", "IN-NAME", "REMATCH-NAME", "RULE-SET", "AND", "OR", "NOT", "MATCH"
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ParamAllowedTypes = FrozenSet.ToFrozenSet(
        ["GEOIP", "IP-CIDR", "IP-CIDR6", "IP-SUFFIX", "IP-ASN", "RULE-SET"],
        StringComparer.OrdinalIgnoreCase);

    public static string NormalizeTarget(string? target)
    {
        var t = (target ?? "proxy").Trim().ToLowerInvariant();
        return t switch
        {
            "direct" => "direct",
            "reject" or "reject-drop" or "block" => "reject",
            _ => "proxy"
        };
    }

    public static string ToCoreRuleTarget(string? target) =>
        NormalizeTarget(target) switch
        {
            "direct" => "DIRECT",
            "reject" => "REJECT",
            _ => AppConstants.ProxyGroup
        };

    public static LocalRuleRecord ValidateAndNormalize(LocalRuleRecord input)
    {
        var id = string.IsNullOrWhiteSpace(input.Id) ? Guid.NewGuid().ToString() : input.Id.Trim();
        var name = string.IsNullOrWhiteSpace(input.Name) ? "Local Rule" : input.Name.Trim();
        var mode = string.Equals(input.Mode, "text", StringComparison.OrdinalIgnoreCase) ? "text" : "structured";

        if (mode == "text")
        {
            var rawJoined = string.Join('\n', input.Rules ?? []);
            var rules = NormalizeTextRules(rawJoined);
            if (rules.Count == 0)
                throw new ArgumentException("At least one valid rule line is required.");

            return new LocalRuleRecord
            {
                Id = id,
                Name = name,
                Mode = "text",
                MatchType = "domain_suffix",
                Target = "proxy",
                Values = [],
                Rules = rules,
                Enabled = input.Enabled
            };
        }

        var matchKey = (input.MatchType ?? "domain_suffix").Trim().ToLowerInvariant();
        if (!StructuredMatchTypes.ContainsKey(matchKey))
            throw new ArgumentException($"Unsupported matchType: {input.MatchType}");

        var values = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawVal in input.Values ?? [])
        {
            if (string.IsNullOrEmpty(rawVal)) continue;
            var span = rawVal.AsSpan();
            foreach (var range in span.SplitAny("\r\n,"))
            {
                var token = span[range].Trim();
                if (token.IsEmpty) continue;
                if (token.Length > 1024 || token.IndexOf('\0') >= 0)
                    throw new ArgumentException("Rule value is invalid or exceeds 1024 characters.");
                if (matchKey == "ip_asn" && !IsValidAsn(token))
                    throw new ArgumentException($"Invalid IP-ASN number: {token.ToString()}");
                if (matchKey == "ip_cidr" && !TryParseCidr(token, out _))
                    throw new ArgumentException($"Invalid IP-CIDR (expected address/prefix): {token.ToString()}");
                var str = token.ToString();
                if (seen.Add(str))
                    values.Add(str);
            }
        }

        if (values.Count == 0)
            throw new ArgumentException("At least one rule value is required.");
        if (values.Count > MaxRuleLines)
            throw new ArgumentException($"Rule values exceed {MaxRuleLines} entries.");

        return new LocalRuleRecord
        {
            Id = id,
            Name = name,
            Mode = "structured",
            MatchType = matchKey,
            Values = values,
            Target = NormalizeTarget(input.Target),
            Rules = [],
            Enabled = input.Enabled
        };
    }

    public static List<string> NormalizeTextRules(string text)
    {
        if (text.Length > MaxRuleTextBytes)
            throw new ArgumentException("Rule text exceeds maximum 1 MB limit.");

        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rawLine in text.AsSpan().EnumerateLines())
        {
            var line = rawLine.Trim();
            if (line.IsEmpty || line[0] == '#' || line[0] == ';' || line.StartsWith("//", StringComparison.Ordinal))
                continue;
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("+ ", StringComparison.Ordinal))
                line = line[2..].Trim();
            if (line.Length > 1024)
                throw new ArgumentException("Rule line exceeds 1024 characters.");

            if (!CoreConfigBuilder.TrySplitClashRule(line, out var type, out var payload, out var rawTarget, out var rawExtras))
                throw new ArgumentException($"Malformed rule line: {line.ToString()}");
            if (!SupportedTextRuleTypes.Contains(type))
                throw new ArgumentException($"Unsupported rule type: {type}");

            if (type == "MATCH")
            {
                if (rawExtras.Length > 0)
                    throw new ArgumentException("MATCH rule must have format MATCH,<target>.");
                var mTarget = NormalizeRuleTokenTarget(rawTarget);
                var mRule = $"MATCH,{mTarget}";
                if (seen.Add(mRule)) normalized.Add(mRule);
                continue;
            }

            if (type is "AND" or "OR" or "NOT")
            {
                var lTarget = NormalizeRuleTokenTarget(rawTarget);
                var lRule = $"{type},{payload},{lTarget}";
                if (seen.Add(lRule)) normalized.Add(lRule);
                continue;
            }

            if (string.IsNullOrEmpty(payload))
                throw new ArgumentException($"Malformed rule line: {line.ToString()}");

            if (type is "IP-ASN" or "SRC-IP-ASN" && !IsValidAsn(payload.AsSpan()))
                throw new ArgumentException($"Invalid ASN number in rule: {payload}");

            var targetToken = NormalizeRuleTokenTarget(rawTarget);
            List<string>? extras = null;
            foreach (var rawOpt in rawExtras)
            {
                if (string.IsNullOrEmpty(rawOpt)) continue;
                var opt = rawOpt.ToLowerInvariant();
                if (opt is not ("no-resolve" or "src") || !ParamAllowedTypes.Contains(type))
                    throw new ArgumentException($"Unsupported option '{rawOpt}' on {type} rule.");
                extras ??= new List<string>(2);
                extras.Add(opt);
            }

            var assembled = extras is { Count: > 0 }
                ? $"{type},{payload},{targetToken},{string.Join(',', extras)}"
                : $"{type},{payload},{targetToken}";
            if (seen.Add(assembled))
                normalized.Add(assembled);

            if (normalized.Count > MaxRuleLines)
                throw new ArgumentException($"Rule count exceeds {MaxRuleLines}.");
        }

        return normalized;
    }

    public static List<string> BuildRuleLines(IEnumerable<LocalRuleRecord> localRules)
    {
        var output = new List<string>();
        foreach (var rule in localRules)
        {
            if (!rule.Enabled) continue;
            if (string.Equals(rule.Mode, "text", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var line in rule.Rules)
                {
                    if (!CoreConfigBuilder.TrySplitClashRule(line, out var type, out var payload, out var rawTgt, out var extras))
                        continue;
                    var tgt = rawTgt.Equals("PROXY", StringComparison.OrdinalIgnoreCase) ? AppConstants.ProxyGroup : rawTgt;
                    if (type == "MATCH")
                    {
                        output.Add($"MATCH,{tgt}");
                    }
                    else
                    {
                        output.Add(extras.Length > 0
                            ? $"{type},{payload},{tgt},{string.Join(',', extras)}"
                            : $"{type},{payload},{tgt}");
                    }
                }
            }
            else if (StructuredMatchTypes.TryGetValue(rule.MatchType, out var clashType))
            {
                var target = ToCoreRuleTarget(rule.Target);
                foreach (var val in rule.Values)
                {
                    if (rule.MatchType == "ip_cidr")
                    {
                        if (!TryParseCidr(val, out var isV6)) continue;
                        output.Add($"{(isV6 ? "IP-CIDR6" : "IP-CIDR")},{val},{target}");
                    }
                    else if (rule.MatchType == "domain" && val.Contains('*'))
                    {
                        output.Add($"DOMAIN-WILDCARD,{val},{target}");
                    }
                    else
                    {
                        output.Add($"{clashType},{val},{target}");
                    }
                }
            }
        }
        return output;
    }

    public static List<string> RuleListToClashRules(string rawText, string target)
    {
        var ruleTarget = ToCoreRuleTarget(target);
        var domain = new List<string>();
        var suffix = new List<string>();
        var wildcard = new List<string>();
        var keyword = new List<string>();
        var cidr = new List<(string Val, bool IsV6, bool NoResolve)>();
        var proc = new List<string>();

        Span<char> kindBuf = stackalloc char[32];

        foreach (var rawLine in (rawText ?? "").AsSpan().EnumerateLines())
        {
            var line = rawLine.Trim();
            if (line.IsEmpty ||
                line[0] == '#' ||
                line[0] == ';' ||
                line.StartsWith("//", StringComparison.Ordinal) ||
                line.StartsWith("payload:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("behavior:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("rules:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (line[0] == '-')
                line = line[1..].TrimStart();
            var commentIdx = line.IndexOf(" #", StringComparison.Ordinal);
            if (commentIdx >= 0)
                line = line[..commentIdx].Trim();
            line = line.Trim("'\"").Trim();
            if (line.IsEmpty) continue;

            var firstComma = line.IndexOf(',');
            if (firstComma >= 0)
            {
                var kindRaw = line[..firstComma].Trim();
                var afterFirst = line[(firstComma + 1)..];
                var secondComma = afterFirst.IndexOf(',');
                var valSpan = (secondComma >= 0 ? afterFirst[..secondComma] : afterFirst).Trim();
                if (valSpan.IsEmpty) continue;

                var noResolve = false;
                if (secondComma >= 0)
                {
                    var extrasSpan = afterFirst[(secondComma + 1)..];
                    foreach (var r in extrasSpan.Split(','))
                    {
                        if (extrasSpan[r].Trim().Equals("no-resolve", StringComparison.OrdinalIgnoreCase))
                        {
                            noResolve = true;
                            break;
                        }
                    }
                }

                // Strip embedded spaces in kind without heap allocation for typical rule tokens
                var kindSpan = StripSpaces(kindRaw, kindBuf);

                if (kindSpan.Equals("DOMAIN", StringComparison.OrdinalIgnoreCase) ||
                    kindSpan.Equals("HOST", StringComparison.OrdinalIgnoreCase))
                {
                    domain.Add(valSpan.ToString());
                }
                else if (kindSpan.Equals("DOMAIN-SUFFIX", StringComparison.OrdinalIgnoreCase) ||
                         kindSpan.Equals("HOST-SUFFIX", StringComparison.OrdinalIgnoreCase))
                {
                    suffix.Add(valSpan.ToString());
                }
                else if (kindSpan.Equals("DOMAIN-WILDCARD", StringComparison.OrdinalIgnoreCase))
                {
                    wildcard.Add(valSpan.ToString());
                }
                else if (kindSpan.Equals("DOMAIN-KEYWORD", StringComparison.OrdinalIgnoreCase) ||
                         kindSpan.Equals("HOST-KEYWORD", StringComparison.OrdinalIgnoreCase))
                {
                    keyword.Add(valSpan.ToString());
                }
                else if (kindSpan.Equals("IP-CIDR", StringComparison.OrdinalIgnoreCase) ||
                         kindSpan.Equals("IP-CIDR6", StringComparison.OrdinalIgnoreCase) ||
                         kindSpan.Equals("IP6-CIDR", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseCidr(valSpan, out var isV6))
                        cidr.Add((valSpan.ToString(), isV6, noResolve));
                }
                else if (kindSpan.Equals("PROCESS-NAME", StringComparison.OrdinalIgnoreCase))
                {
                    proc.Add(valSpan.ToString());
                }
            }
            else
            {
                // Skip YAML key: value header lines (e.g. "format: yaml") that aren't IPv6 CIDRs
                if (line.IndexOf(": ", StringComparison.Ordinal) >= 0 && !TryParseCidr(line, out _))
                    continue;
                if (line.StartsWith("+.", StringComparison.Ordinal)) suffix.Add(line[2..].ToString());
                else if (line[0] == '.') suffix.Add(line[1..].ToString());
                else if (line.StartsWith("*.", StringComparison.Ordinal) || line.IndexOf('*') >= 0) wildcard.Add(line.ToString());
                else if (TryParseCidr(line, out var isV6)) cidr.Add((line.ToString(), isV6, false));
                else if (line.IndexOf(' ') < 0 && line.IndexOf('/') < 0) suffix.Add(line.ToString());
            }
        }

        var result = new List<string>(domain.Count + suffix.Count + wildcard.Count + keyword.Count + cidr.Count + proc.Count);
        foreach (var v in domain) result.Add($"DOMAIN,{v},{ruleTarget}");
        foreach (var v in suffix) result.Add($"DOMAIN-SUFFIX,{v},{ruleTarget}");
        foreach (var v in wildcard) result.Add($"DOMAIN-WILDCARD,{v},{ruleTarget}");
        foreach (var v in keyword) result.Add($"DOMAIN-KEYWORD,{v},{ruleTarget}");
        foreach (var (v, isV6, noRes) in cidr)
            result.Add(noRes ? $"{(isV6 ? "IP-CIDR6" : "IP-CIDR")},{v},{ruleTarget},no-resolve" : $"{(isV6 ? "IP-CIDR6" : "IP-CIDR")},{v},{ruleTarget}");
        foreach (var v in proc) result.Add($"PROCESS-NAME,{v},{ruleTarget}");
        return result;
    }

    private static ReadOnlySpan<char> StripSpaces(ReadOnlySpan<char> source, Span<char> scratch)
    {
        if (source.IndexOf(' ') < 0)
            return source;
        if (source.Length <= scratch.Length)
        {
            var len = 0;
            foreach (var ch in source)
            {
                if (ch != ' ') scratch[len++] = ch;
            }
            return scratch[..len];
        }
        return source.ToString().Replace(" ", "", StringComparison.Ordinal);
    }

    private static bool TryParseCidr(ReadOnlySpan<char> raw, out bool isV6)
    {
        isV6 = false;
        var slash = raw.IndexOf('/');
        if (slash <= 0 || slash >= raw.Length - 1) return false;
        if (!System.Net.IPAddress.TryParse(raw[..slash], out var ip)) return false;
        if (!int.TryParse(raw[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)) return false;
        isV6 = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
        return prefix >= 0 && prefix <= (isV6 ? 128 : 32);
    }

    private static string NormalizeRuleTokenTarget(string rawTarget)
    {
        var t = rawTarget.Trim();
        if (t.Equals("DIRECT", StringComparison.OrdinalIgnoreCase)) return "DIRECT";
        if (t.Equals("REJECT", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("REJECT-DROP", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("BLOCK", StringComparison.OrdinalIgnoreCase))
            return "REJECT";
        if (t.Equals("PROXY", StringComparison.OrdinalIgnoreCase) ||
            t.Equals(AppConstants.ProxyGroup, StringComparison.OrdinalIgnoreCase))
            return "PROXY";
        throw new ArgumentException($"Unsupported rule target '{rawTarget}'. Use PROXY, DIRECT, or REJECT.");
    }

    private static bool IsValidAsn(ReadOnlySpan<char> s)
    {
        if (s.Length is < 1 or > 10) return false;
        foreach (var ch in s)
        {
            if (!char.IsAsciiDigit(ch)) return false;
        }
        return uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1;
    }
}
