using System.Globalization;
using System.Text.RegularExpressions;
using Dart.Core.Converter;
using Dart.Core.Models;

namespace Dart.Core.Parsers;

public static partial class LocalRulesEngine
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
        };

    private static readonly HashSet<string> SupportedTextRuleTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "DOMAIN", "DOMAIN-SUFFIX", "DOMAIN-KEYWORD", "IP-CIDR", "IP-ASN", "PROCESS-NAME",
        "DOMAIN-REGEX", "DOMAIN-WILDCARD", "GEOSITE", "GEOIP", "SRC-GEOIP", "IP-CIDR6",
        "SRC-IP-CIDR", "IP-SUFFIX", "SRC-IP-SUFFIX", "SRC-IP-ASN", "SRC-PORT", "DST-PORT",
        "IN-PORT", "DSCP", "PROCESS-PATH", "PROCESS-NAME-REGEX", "PROCESS-PATH-REGEX",
        "PROCESS-NAME-WILDCARD", "PROCESS-PATH-WILDCARD", "NETWORK", "UID", "IN-TYPE",
        "IN-USER", "IN-NAME", "REMATCH-NAME", "RULE-SET", "AND", "OR", "NOT", "MATCH"
    };

    private static readonly HashSet<string> ParamAllowedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "GEOIP", "IP-CIDR", "IP-CIDR6", "IP-SUFFIX", "IP-ASN", "RULE-SET"
    };

    [GeneratedRegex(@"^\d{1,10}$")]
    private static partial Regex AsnDigitsRegex();

    [GeneratedRegex(@"/\d{1,3}$")]
    private static partial Regex CidrSuffixRegex();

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

    public static string ToMihomoRuleTarget(string? target) =>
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
            foreach (var token in (rawVal ?? "").Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (token.Length > 1024 || token.Contains('\0'))
                    throw new ArgumentException("Rule value is invalid or exceeds 1024 characters.");
                if (matchKey == "ip_asn" && !IsValidAsn(token))
                    throw new ArgumentException($"Invalid IP-ASN number: {token}");
                if (matchKey == "ip_cidr" && !TryParseCidr(token, out _))
                    throw new ArgumentException($"Invalid IP-CIDR (expected address/prefix): {token}");
                if (seen.Add(token))
                    values.Add(token);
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

        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith(';') || line.StartsWith("//", StringComparison.Ordinal))
                continue;
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("+ ", StringComparison.Ordinal))
                line = line[2..].Trim();
            if (line.Length > 1024)
                throw new ArgumentException("Rule line exceeds 1024 characters.");

            if (!MihomoConfigBuilder.TrySplitClashRule(line, out var type, out var payload, out var rawTarget, out var rawExtras))
                throw new ArgumentException($"Malformed rule line: {line}");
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
                throw new ArgumentException($"Malformed rule line: {line}");

            if (type is "IP-ASN" or "SRC-IP-ASN" && !IsValidAsn(payload))
                throw new ArgumentException($"Invalid ASN number in rule: {payload}");

            var targetToken = NormalizeRuleTokenTarget(rawTarget);
            var extras = new List<string>();
            foreach (var rawOpt in rawExtras)
            {
                if (string.IsNullOrEmpty(rawOpt)) continue;
                var opt = rawOpt.ToLowerInvariant();
                if (opt is not ("no-resolve" or "src") || !ParamAllowedTypes.Contains(type))
                    throw new ArgumentException($"Unsupported option '{rawOpt}' on {type} rule.");
                extras.Add(opt);
            }

            var assembled = extras.Count > 0
                ? $"{type},{payload},{targetToken},{string.Join(',', extras)}"
                : $"{type},{payload},{targetToken}";
            if (seen.Add(assembled))
                normalized.Add(assembled);

            if (normalized.Count > MaxRuleLines)
                throw new ArgumentException($"Rule count exceeds {MaxRuleLines}.");
        }

        return normalized;
    }

    public static List<string> BuildMihomoLines(IEnumerable<LocalRuleRecord> localRules)
    {
        var output = new List<string>();
        foreach (var rule in localRules)
        {
            if (!rule.Enabled) continue;
            if (string.Equals(rule.Mode, "text", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var line in rule.Rules)
                {
                    if (!MihomoConfigBuilder.TrySplitClashRule(line, out var type, out var payload, out var rawTgt, out var extras))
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
                var target = ToMihomoRuleTarget(rule.Target);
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
        var mihomoTarget = ToMihomoRuleTarget(target);
        var domain = new List<string>();
        var suffix = new List<string>();
        var wildcard = new List<string>();
        var keyword = new List<string>();
        var cidr = new List<(string Val, bool IsV6, bool NoResolve)>();
        var proc = new List<string>();

        foreach (var rawLine in (rawText ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) ||
                line.StartsWith('#') ||
                line.StartsWith(';') ||
                line.StartsWith("//", StringComparison.Ordinal) ||
                line.StartsWith("payload:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("behavior:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("rules:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (line.StartsWith('-'))
                line = line[1..].TrimStart();
            var commentIdx = line.IndexOf(" #", StringComparison.Ordinal);
            if (commentIdx >= 0)
                line = line[..commentIdx].Trim();
            line = line.Trim('\'', '"').Trim();
            if (string.IsNullOrEmpty(line)) continue;

            if (line.Contains(','))
            {
                var parts = line.Split(',').Select(p => p.Trim()).ToArray();
                if (parts.Length < 2 || string.IsNullOrEmpty(parts[1])) continue;
                var kind = parts[0].Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();
                var val = parts[1];
                var noResolve = parts.Skip(2).Any(p => p.Equals("no-resolve", StringComparison.OrdinalIgnoreCase));
                switch (kind)
                {
                    case "DOMAIN" or "HOST": domain.Add(val); break;
                    case "DOMAIN-SUFFIX" or "HOST-SUFFIX": suffix.Add(val); break;
                    case "DOMAIN-WILDCARD": wildcard.Add(val); break;
                    case "DOMAIN-KEYWORD" or "HOST-KEYWORD": keyword.Add(val); break;
                    case "IP-CIDR" or "IP-CIDR6" or "IP6-CIDR":
                        if (TryParseCidr(val, out var isV6))
                            cidr.Add((val, isV6, noResolve));
                        break;
                    case "PROCESS-NAME": proc.Add(val); break;
                }
            }
            else
            {
                // Skip YAML key: value header lines (e.g. "format: yaml") that aren't IPv6 CIDRs
                if (line.Contains(": ", StringComparison.Ordinal) && !TryParseCidr(line, out _))
                    continue;
                if (line.StartsWith("+.", StringComparison.Ordinal)) suffix.Add(line[2..]);
                else if (line.StartsWith('.')) suffix.Add(line[1..]);
                else if (line.StartsWith("*.", StringComparison.Ordinal) || line.Contains('*')) wildcard.Add(line);
                else if (TryParseCidr(line, out var isV6)) cidr.Add((line, isV6, false));
                else if (!line.Contains(' ') && !line.Contains('/')) suffix.Add(line);
            }
        }

        var result = new List<string>(domain.Count + suffix.Count + wildcard.Count + keyword.Count + cidr.Count + proc.Count);
        foreach (var v in domain) result.Add($"DOMAIN,{v},{mihomoTarget}");
        foreach (var v in suffix) result.Add($"DOMAIN-SUFFIX,{v},{mihomoTarget}");
        foreach (var v in wildcard) result.Add($"DOMAIN-WILDCARD,{v},{mihomoTarget}");
        foreach (var v in keyword) result.Add($"DOMAIN-KEYWORD,{v},{mihomoTarget}");
        foreach (var (v, isV6, noRes) in cidr)
            result.Add(noRes ? $"{(isV6 ? "IP-CIDR6" : "IP-CIDR")},{v},{mihomoTarget},no-resolve" : $"{(isV6 ? "IP-CIDR6" : "IP-CIDR")},{v},{mihomoTarget}");
        foreach (var v in proc) result.Add($"PROCESS-NAME,{v},{mihomoTarget}");
        return result;
    }

    private static bool TryParseCidr(string raw, out bool isV6)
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

    private static bool IsValidAsn(string s) =>
        AsnDigitsRegex().IsMatch(s) &&
        uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) &&
        n >= 1;
}
