using System.Collections.Frozen;
using Dart.Core.Models;
using Dart.Core.Storage;

namespace Dart.Core.Parsers;

public static class NodeRegionDetector
{
    public const string OtherRegion = "ZZ";

    private readonly record struct CompiledAlias(string Text, bool IsAscii);
    private readonly record struct CompiledRegion(string Code, CompiledAlias[] Aliases, string ZhName, string EnName);

    private static readonly (string Code, string[] Aliases, string ZhName, string EnName)[] RegionDefinitions =
    [
        ("HK", ["香港", "hong kong", "hongkong"], "中国香港", "Hong Kong"),
        ("TW", ["台湾", "台灣", "台北", "臺北", "新北", "台中", "臺中", "高雄", "台南", "臺南", "彰化", "桃园", "桃園", "taiwan", "taipei", "taichung", "kaohsiung", "hinet", "chunghwa"], "中国台湾", "Taiwan"),
        ("MO", ["澳门", "澳門", "macau", "macao"], "中国澳门", "Macau"),
        ("JP", ["日本", "japan", "tokyo", "osaka", "东京", "東京", "大阪"], "日本", "Japan"),
        ("SG", ["新加坡", "狮城", "獅城", "singapore"], "新加坡", "Singapore"),
        ("US", ["美国", "美國", "united states", "america", "los angeles", "san jose", "san francisco", "seattle", "new york", "silicon valley", "dallas", "chicago", "miami", "洛杉矶", "洛杉磯", "圣何塞", "聖何塞", "西雅图", "西雅圖", "纽约", "紐約", "硅谷"], "美国", "United States"),
        ("KR", ["韩国", "韓國", "南韩", "南韓", "korea", "seoul", "chuncheon", "首尔", "首爾", "春川"], "韩国", "South Korea"),
        ("GB", ["英国", "英國", "united kingdom", "britain", "london", "伦敦", "倫敦"], "英国", "United Kingdom"),
        ("DE", ["德国", "德國", "germany", "frankfurt", "法兰克福", "法蘭克福", "柏林"], "德国", "Germany"),
        ("FR", ["法国", "法國", "france", "paris", "巴黎"], "法国", "France"),
        ("CA", ["加拿大", "canada", "toronto", "vancouver", "montreal", "多伦多", "多倫多", "温哥华", "溫哥華", "蒙特利尔"], "加拿大", "Canada"),
        ("AU", ["澳大利亚", "澳大利亞", "澳洲", "australia", "sydney", "melbourne", "悉尼", "墨尔本", "墨爾本"], "澳大利亚", "Australia"),
        ("RU", ["俄罗斯", "俄羅斯", "russia", "moscow", "莫斯科", "圣彼得堡", "聖彼得堡"], "俄罗斯", "Russia"),
        // Keep ID ("印度尼西亚") before IN ("印度") so Indonesian nodes never match the shorter "印度" prefix.
        ("ID", ["印度尼西亚", "印度尼西亞", "印尼", "indonesia", "jakarta", "雅加达", "雅加達"], "印度尼西亚", "Indonesia"),
        ("IN", ["印度", "india", "mumbai", "孟买", "孟買"], "印度", "India"),
        ("NL", ["荷兰", "荷蘭", "netherlands", "amsterdam", "阿姆斯特丹"], "荷兰", "Netherlands"),
        ("CH", ["瑞士", "switzerland", "zurich", "苏黎世", "蘇黎世"], "瑞士", "Switzerland"),
        ("SE", ["瑞典", "sweden", "stockholm", "斯德哥尔摩", "斯德哥爾摩"], "瑞典", "Sweden"),
        ("FI", ["芬兰", "芬蘭", "finland", "helsinki", "赫尔辛基", "赫爾辛基"], "芬兰", "Finland"),
        ("TR", ["土耳其", "turkey", "türkiye", "istanbul", "伊斯坦布尔", "伊斯坦布爾"], "土耳其", "Türkiye"),
        ("BR", ["巴西", "brazil", "sao paulo", "são paulo", "圣保罗", "聖保羅"], "巴西", "Brazil"),
        ("MY", ["马来西亚", "馬來西亞", "大马", "malaysia", "kuala lumpur", "吉隆坡"], "马来西亚", "Malaysia"),
        ("TH", ["泰国", "泰國", "thailand", "bangkok", "曼谷"], "泰国", "Thailand"),
        ("VN", ["越南", "vietnam", "ho chi minh", "hanoi", "胡志明", "河内"], "越南", "Vietnam"),
        ("PH", ["菲律宾", "菲律賓", "philippines", "manila", "马尼拉", "馬尼拉"], "菲律宾", "Philippines"),
        ("AE", ["阿联酋", "阿聯酋", "迪拜", "dubai", "united arab emirates"], "阿联酋", "United Arab Emirates"),
        ("AR", ["阿根廷", "argentina", "buenos aires"], "阿根廷", "Argentina"),
        ("IT", ["意大利", "義大利", "italy", "milan", "rome", "米兰", "米蘭"], "意大利", "Italy"),
        ("ES", ["西班牙", "spain", "madrid", "马德里", "馬德里"], "西班牙", "Spain"),
        ("PL", ["波兰", "波蘭", "poland", "warsaw", "华沙", "華沙"], "波兰", "Poland"),
        ("UA", ["乌克兰", "烏克蘭", "ukraine", "kyiv"], "乌克兰", "Ukraine"),
        ("MX", ["墨西哥", "mexico"], "墨西哥", "Mexico"),
        ("CL", ["智利", "chile", "santiago"], "智利", "Chile"),
        ("ZA", ["南非", "south africa", "johannesburg"], "南非", "South Africa"),
        ("IE", ["爱尔兰", "愛爾蘭", "ireland", "dublin", "都柏林"], "爱尔兰", "Ireland"),
        ("NO", ["挪威", "norway", "oslo", "奥斯陆", "奧斯陸"], "挪威", "Norway"),
        ("DK", ["丹麦", "丹麥", "denmark", "copenhagen", "哥本哈根"], "丹麦", "Denmark"),
        ("AT", ["奥地利", "奧地利", "austria", "vienna", "维也纳", "維也納"], "奥地利", "Austria"),
        ("BE", ["比利时", "比利時", "belgium", "brussels", "布鲁塞尔"], "比利时", "Belgium"),
        ("NZ", ["新西兰", "新西蘭", "纽西兰", "new zealand", "auckland", "奥克兰"], "新西兰", "New Zealand"),
        ("IL", ["以色列", "israel", "tel aviv"], "以色列", "Israel"),
        ("KZ", ["哈萨克斯坦", "哈薩克斯坦", "kazakhstan"], "哈萨克斯坦", "Kazakhstan"),
        ("LU", ["卢森堡", "盧森堡", "luxembourg"], "卢森堡", "Luxembourg"),
        ("CZ", ["捷克", "czech", "prague", "布拉格"], "捷克", "Czechia"),
        ("RO", ["罗马尼亚", "羅馬尼亞", "romania", "bucharest"], "罗马尼亚", "Romania"),
        ("PT", ["葡萄牙", "portugal", "lisbon", "里斯本"], "葡萄牙", "Portugal"),
        ("GR", ["希腊", "希臘", "greece", "athens", "雅典"], "希腊", "Greece"),
        ("HU", ["匈牙利", "hungary", "budapest", "布达佩斯"], "匈牙利", "Hungary"),
        ("SA", ["沙特", "沙特阿拉伯", "saudi arabia", "riyadh"], "沙特阿拉伯", "Saudi Arabia"),
        // Keep CN last so specific regions ("中国台湾", "中国香港", "上海-东京 IEPL") always match before Mainland China.
        ("CN", ["中国大陆", "中國大陸", "大陆", "大陸", "回国", "回國", "mainland china", "china", "中国", "中國", "beijing", "shanghai", "guangzhou", "shenzhen", "hangzhou", "北京", "上海", "广州", "廣州", "深圳", "杭州"], "中国大陆", "Mainland China")
    ];

    private static readonly CompiledRegion[] CompiledRegions = RegionDefinitions
        .Select(static r => new CompiledRegion(
            r.Code,
            r.Aliases.Select(static a => new CompiledAlias(a, a.All(static c => c < 128))).ToArray(),
            r.ZhName,
            r.EnName))
        .ToArray();

    private static readonly FrozenSet<string> KnownCodes = RegionDefinitions.Select(r => r.Code).ToFrozenSet(StringComparer.Ordinal);

    // Exclude 2-letter codes that commonly collide with ordinary English words in node labels (still matched via flags/aliases/alpha-3).
    private static readonly FrozenSet<string> ExcludedAlpha2Tokens = FrozenSet.ToFrozenSet(["NO", "AT"], StringComparer.Ordinal);

    // ISO 3166-1 alpha-3 codes and unambiguous proxy/IATA codes (case-sensitive uppercase matching).
    private static readonly FrozenDictionary<string, string> Alpha3TokenMap = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["HKG"] = "HK",
        ["TWN"] = "TW", ["TPE"] = "TW", ["KHH"] = "TW",
        ["MAC"] = "MO", ["MFM"] = "MO",
        ["JPN"] = "JP", ["TYO"] = "JP", ["NRT"] = "JP", ["HND"] = "JP", ["OSA"] = "JP", ["KIX"] = "JP",
        ["SGP"] = "SG", ["SIN"] = "SG",
        ["USA"] = "US", ["LAX"] = "US", ["SJC"] = "US", ["SFO"] = "US", ["SEA"] = "US", ["NYC"] = "US", ["JFK"] = "US", ["ORD"] = "US", ["DFW"] = "US", ["IAD"] = "US", ["MIA"] = "US",
        ["KOR"] = "KR", ["ICN"] = "KR", ["SEL"] = "KR",
        ["GBR"] = "GB", ["LHR"] = "GB", ["LON"] = "GB",
        ["DEU"] = "DE",
        ["FRA"] = "FR", ["CDG"] = "FR", ["PAR"] = "FR",
        ["CAN"] = "CA", ["YYZ"] = "CA", ["YVR"] = "CA",
        ["AUS"] = "AU", ["SYD"] = "AU", ["MEL"] = "AU",
        ["RUS"] = "RU", ["MOW"] = "RU",
        ["IND"] = "IN", ["BOM"] = "IN",
        ["NLD"] = "NL", ["AMS"] = "NL",
        ["CHE"] = "CH", ["ZRH"] = "CH",
        ["SWE"] = "SE", ["ARN"] = "SE",
        ["FIN"] = "FI", ["HEL"] = "FI",
        ["TUR"] = "TR", ["IST"] = "TR",
        ["BRA"] = "BR", ["GRU"] = "BR", ["SAO"] = "BR",
        ["MYS"] = "MY", ["KUL"] = "MY",
        ["THA"] = "TH", ["BKK"] = "TH",
        ["VNM"] = "VN", ["SGN"] = "VN",
        ["PHL"] = "PH", ["MNL"] = "PH",
        ["IDN"] = "ID", ["CGK"] = "ID",
        ["ARE"] = "AE", ["UAE"] = "AE", ["DXB"] = "AE",
        ["ARG"] = "AR", ["EZE"] = "AR",
        ["ITA"] = "IT", ["MIL"] = "IT",
        ["ESP"] = "ES", ["MAD"] = "ES",
        ["POL"] = "PL", ["WAW"] = "PL",
        ["UKR"] = "UA", ["KBP"] = "UA",
        ["MEX"] = "MX",
        ["CHL"] = "CL",
        ["ZAF"] = "ZA",
        ["IRL"] = "IE", ["DUB"] = "IE",
        ["NOR"] = "NO", ["OSL"] = "NO",
        ["DNK"] = "DK", ["CPH"] = "DK",
        ["AUT"] = "AT", ["VIE"] = "AT",
        ["BEL"] = "BE", ["BRU"] = "BE",
        ["NZL"] = "NZ", ["AKL"] = "NZ",
        ["ISR"] = "IL", ["TLV"] = "IL",
        ["KAZ"] = "KZ",
        ["LUX"] = "LU",
        ["CZE"] = "CZ", ["PRG"] = "CZ",
        ["ROU"] = "RO",
        ["PRT"] = "PT", ["LIS"] = "PT",
        ["GRC"] = "GR", ["ATH"] = "GR",
        ["HUN"] = "HU", ["BUD"] = "HU",
        ["SAU"] = "SA",
        ["CHN"] = "CN"
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // Unambiguous alpha-3 codes safe to match case-insensitively (e.g. "Twn-01", "twn02", "hkg01", "usa12").
    private static readonly FrozenDictionary<string, string> CaseInsensitiveAlpha3Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["TWN"] = "TW", ["TPE"] = "TW",
        ["HKG"] = "HK",
        ["JPN"] = "JP",
        ["SGP"] = "SG",
        ["USA"] = "US",
        ["KOR"] = "KR",
        ["GBR"] = "GB",
        ["DEU"] = "DE",
        ["NLD"] = "NL",
        ["CHE"] = "CH",
        ["MYS"] = "MY",
        ["VNM"] = "VN",
        ["PHL"] = "PH",
        ["IDN"] = "ID",
        ["UKR"] = "UA",
        ["NZL"] = "NZ",
        ["CHN"] = "CN"
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // Unambiguous alpha-2 codes safe to match case-insensitively (never ordinary English words, e.g. "tw-01", "Tw02", "hk01").
    private static readonly FrozenDictionary<string, string> CaseInsensitiveAlpha2Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["HK"] = "HK",
        ["TW"] = "TW",
        ["JP"] = "JP",
        ["SG"] = "SG",
        ["KR"] = "KR",
        ["UK"] = "GB",
        ["GB"] = "GB"
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, CompiledRegion> RegionByCode =
        CompiledRegions.ToFrozenDictionary(static r => r.Code, StringComparer.Ordinal);

    public static string DetectRegion(ProxyNode node)
    {
        var name = node.Name ?? "";

        // Mainland China iOS/macOS devices hide the Taiwan flag emoji, so providers frequently substitute 🇨🇳
        // for Taiwan (and occasionally HK/MO) nodes or prefix transit routes like "🇨🇳→🇭🇰".
        // Therefore, a non-CN flag is authoritative immediately, while a CN flag defers to explicit non-CN region text/tokens.
        var flag = TryExtractFlagRegion(name);
        if (flag != null && flag != "CN")
            return flag;

        Span<char> lowerStack = name.Length <= 256 ? stackalloc char[name.Length] : [];
        if (name.Length <= 256)
            name.AsSpan().ToLowerInvariant(lowerStack);
        ReadOnlySpan<char> lowerSpan = name.Length <= 256 ? lowerStack : name.ToLowerInvariant().AsSpan();

        var nonCnMatch = TryMatchRegionFromName(name.AsSpan(), lowerSpan, includeMainlandChina: false);
        if (nonCnMatch != null)
            return nonCnMatch;

        var serverCcTld = TryExtractServerCcTld(node.Server);
        if (serverCcTld != null && serverCcTld != "CN")
            return serverCcTld;

        if (flag == "CN")
            return "CN";

        var cnMatch = TryMatchRegionFromName(name.AsSpan(), lowerSpan, includeMainlandChina: true);
        if (cnMatch != null)
            return cnMatch;

        if (serverCcTld == "CN")
            return "CN";

        return OtherRegion;
    }

    private static bool ContainsRegionAlias(ReadOnlySpan<char> lowerText, in CompiledAlias alias)
    {
        var pattern = alias.Text.AsSpan();
        if (!alias.IsAscii)
            return lowerText.IndexOf(pattern, StringComparison.Ordinal) >= 0;

        var start = 0;
        while (start <= lowerText.Length - pattern.Length)
        {
            var rel = lowerText[start..].IndexOf(pattern, StringComparison.Ordinal);
            if (rel < 0)
                return false;
            var idx = start + rel;
            var leftOk = idx == 0 || !IsAsciiLetter(lowerText[idx - 1]);
            var endIdx = idx + pattern.Length;
            var rightOk = endIdx >= lowerText.Length || !IsAsciiLetter(lowerText[endIdx]);
            if (leftOk && rightOk)
                return true;
            start = idx + 1;
        }
        return false;
    }

    private static bool IsAsciiLetter(char c) => (uint)(c - 'a') <= ('z' - 'a');

    private static string? TryMatchRegionFromName(ReadOnlySpan<char> name, ReadOnlySpan<char> lower, bool includeMainlandChina)
    {
        foreach (ref readonly var region in CompiledRegions.AsSpan())
        {
            if (includeMainlandChina ? region.Code != "CN" : region.Code == "CN")
                continue;
            foreach (ref readonly var alias in region.Aliases.AsSpan())
            {
                if (ContainsRegionAlias(lower, in alias))
                    return region.Code;
            }
        }

        var alpha3Lookup = Alpha3TokenMap.GetAlternateLookup<ReadOnlySpan<char>>();
        var alpha3CiLookup = CaseInsensitiveAlpha3Map.GetAlternateLookup<ReadOnlySpan<char>>();
        var alpha2CiLookup = CaseInsensitiveAlpha2Map.GetAlternateLookup<ReadOnlySpan<char>>();
        var knownLookup = KnownCodes.GetAlternateLookup<ReadOnlySpan<char>>();
        var excludedLookup = ExcludedAlpha2Tokens.GetAlternateLookup<ReadOnlySpan<char>>();

        string? hit3Upper = null;
        string? hit3Mixed = null;
        string? hit2Upper = null;
        string? hit2Mixed = null;

        var i = 0;
        var len = name.Length;
        while (i < len)
        {
            if (!char.IsAsciiLetter(name[i]))
            {
                i++;
                continue;
            }
            var start = i;
            var allUpper = true;
            while (i < len && char.IsAsciiLetter(name[i]))
            {
                if (!char.IsAsciiLetterUpper(name[i])) allUpper = false;
                i++;
            }
            var tokLen = i - start;
            if (tokLen is not (2 or 3))
                continue;
            if (start > 0 && char.IsLetterOrDigit(name[start - 1]))
                continue;
            if (i < len && char.IsLetter(name[i]))
                continue;

            var tok = name.Slice(start, tokLen);
            if (tokLen == 3)
            {
                if (allUpper && hit3Upper == null &&
                    alpha3Lookup.TryGetValue(tok, out var m3u) &&
                    (includeMainlandChina ? m3u == "CN" : m3u != "CN"))
                {
                    hit3Upper = m3u;
                    return hit3Upper;
                }
                if (hit3Mixed == null &&
                    alpha3CiLookup.TryGetValue(tok, out var m3m) &&
                    (includeMainlandChina ? m3m == "CN" : m3m != "CN"))
                {
                    hit3Mixed = m3m;
                }
            }
            else
            {
                if (allUpper && hit2Upper == null)
                {
                    if (tok.SequenceEqual("UK"))
                    {
                        if (!includeMainlandChina) hit2Upper = "GB";
                    }
                    else if (!excludedLookup.Contains(tok) && knownLookup.TryGetValue(tok, out var canonical))
                    {
                        if (!(canonical == "CN" && IsCn2RouteTag(name, i)) &&
                            (includeMainlandChina ? canonical == "CN" : canonical != "CN"))
                        {
                            hit2Upper = canonical;
                        }
                    }
                }
                if (!includeMainlandChina && hit2Mixed == null &&
                    alpha2CiLookup.TryGetValue(tok, out var m2m))
                {
                    hit2Mixed = m2m;
                }
            }
        }

        return hit3Upper ?? hit3Mixed ?? hit2Upper ?? hit2Mixed;
    }

    private static bool IsCn2RouteTag(ReadOnlySpan<char> text, int afterIdx)
    {
        if (afterIdx >= text.Length || text[afterIdx] != '2')
            return false;
        // "CN2" followed by end or non-digit (e.g. "CN2", "CN2-GIA", "CN2 GT") is China Telecom's overseas route tag.
        return afterIdx + 1 >= text.Length || !char.IsDigit(text[afterIdx + 1]);
    }

    private static string? TryExtractServerCcTld(string? rawServer)
    {
        if (string.IsNullOrWhiteSpace(rawServer)) return null;
        var span = rawServer.AsSpan().Trim().TrimEnd('.');
        if (span.Length < 4) return null;
        var lastDot = span.LastIndexOf('.');
        if (lastDot < 1 || span.Length - lastDot - 1 != 2) return null;
        var c0 = span[lastDot + 1];
        var c1 = span[lastDot + 2];
        if (!char.IsAsciiLetter(c0) || !char.IsAsciiLetter(c1)) return null;
        Span<char> upper = [char.ToUpperInvariant(c0), char.ToUpperInvariant(c1)];
        if (upper.SequenceEqual("UK")) return "GB";
        return KnownCodes.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(upper, out var canonical) ? canonical : null;
    }

    private static string? TryExtractFlagRegion(string text)
    {
        string? lastNonCn = null;
        var sawCn = false;
        int? firstIndicator = null;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is >= 0x1F1E6 and <= 0x1F1FF)
            {
                if (firstIndicator == null)
                {
                    firstIndicator = rune.Value;
                }
                else
                {
                    var c1 = (char)('A' + (firstIndicator.Value - 0x1F1E6));
                    var c2 = (char)('A' + (rune.Value - 0x1F1E6));
                    var code = new string([c1, c2]);
                    if (code == "CN") sawCn = true;
                    else lastNonCn = code;
                    firstIndicator = null;
                }
            }
            else
            {
                firstIndicator = null;
            }
        }
        return lastNonCn ?? (sawCn ? "CN" : null);
    }

    public static List<string> FilterSmartRegionMembers(
        IReadOnlyList<ProxyNode> nodes,
        IReadOnlyList<string> proxyNames,
        IEnumerable<string>? selectedRegions)
    {
        var normalized = AppStore.NormalizeSmartRegions(selectedRegions);
        if (normalized.Count == 0)
            return [.. proxyNames];

        var allowed = normalized.ToHashSet(StringComparer.Ordinal);
        var filtered = new List<string>();
        var count = Math.Min(nodes.Count, proxyNames.Count);
        for (var i = 0; i < count; i++)
        {
            if (allowed.Contains(DetectRegion(nodes[i])))
                filtered.Add(proxyNames[i]);
        }

        return filtered.Count > 0 ? filtered : [.. proxyNames];
    }

    public static string GetRegionLabel(string code, string language)
    {
        var upper = (code ?? OtherRegion).Trim().ToUpperInvariant();
        var isEn = string.Equals(language, "en", StringComparison.OrdinalIgnoreCase);
        if (upper == OtherRegion)
            return isEn ? "Other / Unrecognized" : "其他 / 未识别";

        if (RegionByCode.TryGetValue(upper, out var def))
            return isEn ? $"{def.Code} · {def.EnName}" : $"{def.Code} · {def.ZhName}";
        return upper;
    }

    public static List<NodeRegionSummary> SummarizeRegions(IEnumerable<ProxyNode> nodes, string language)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var n in nodes)
        {
            var r = DetectRegion(n);
            counts[r] = counts.GetValueOrDefault(r) + 1;
        }

        return counts
            .OrderBy(kv => kv.Key == OtherRegion ? 1 : 0)
            .ThenByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new NodeRegionSummary
            {
                Code = kv.Key,
                Label = GetRegionLabel(kv.Key, language),
                Count = kv.Value
            })
            .ToList();
    }
}
