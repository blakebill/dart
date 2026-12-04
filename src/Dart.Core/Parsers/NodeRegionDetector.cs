using System.Collections.Frozen;
using Dart.Core.Models;
using Dart.Core.Storage;

namespace Dart.Core.Parsers;

public static class NodeRegionDetector
{
    public const string OtherRegion = "ZZ";

    private readonly record struct CompiledAlias(string Text, bool IsAscii);
    private readonly record struct CompiledRegion(string Code, CompiledAlias[] Aliases, string ZhName, string EnName);

    private static CompiledRegion R(string code, string zh, string en, params string[] aliases) =>
        new(code, aliases.Select(static a => new CompiledAlias(a, a.All(static c => c < 128))).ToArray(), zh, en);

    private static readonly CompiledRegion[] CompiledRegions =
    [
        R("HK", "中国香港", "Hong Kong", "香港", "hong kong", "hongkong"),
        R("TW", "中国台湾", "Taiwan", "台湾", "台灣", "台北", "臺北", "新北", "台中", "臺中", "高雄", "台南", "臺南", "彰化", "桃园", "桃園", "taiwan", "taipei", "taichung", "kaohsiung", "hinet", "chunghwa"),
        R("MO", "中国澳门", "Macau", "澳门", "澳門", "macau", "macao"),
        R("JP", "日本", "Japan", "日本", "japan", "tokyo", "osaka", "东京", "東京", "大阪"),
        R("SG", "新加坡", "Singapore", "新加坡", "狮城", "獅城", "singapore"),
        R("US", "美国", "United States", "美国", "美國", "united states", "america", "los angeles", "san jose", "san francisco", "seattle", "new york", "silicon valley", "dallas", "chicago", "miami", "洛杉矶", "洛杉磯", "圣何塞", "聖何塞", "西雅图", "西雅圖", "纽约", "紐約", "硅谷"),
        R("KR", "韩国", "South Korea", "韩国", "韓國", "南韩", "南韓", "korea", "seoul", "chuncheon", "首尔", "首爾", "春川"),
        R("GB", "英国", "United Kingdom", "英国", "英國", "united kingdom", "britain", "london", "伦敦", "倫敦"),
        R("DE", "德国", "Germany", "德国", "德國", "germany", "frankfurt", "法兰克福", "法蘭克福", "柏林"),
        R("FR", "法国", "France", "法国", "法國", "france", "paris", "巴黎"),
        R("CA", "加拿大", "Canada", "加拿大", "canada", "toronto", "vancouver", "montreal", "多伦多", "多倫多", "温哥华", "溫哥華", "蒙特利尔"),
        R("AU", "澳大利亚", "Australia", "澳大利亚", "澳大利亞", "澳洲", "australia", "sydney", "melbourne", "悉尼", "墨尔本", "墨爾本"),
        R("RU", "俄罗斯", "Russia", "俄罗斯", "俄羅斯", "russia", "moscow", "莫斯科", "圣彼得堡", "聖彼得堡"),
        // Keep ID ("印度尼西亚") before IN ("印度") so Indonesian nodes never match the shorter "印度" prefix.
        R("ID", "印度尼西亚", "Indonesia", "印度尼西亚", "印度尼西亞", "印尼", "indonesia", "jakarta", "雅加达", "雅加達"),
        R("IN", "印度", "India", "印度", "india", "mumbai", "孟买", "孟買"),
        R("NL", "荷兰", "Netherlands", "荷兰", "荷蘭", "netherlands", "amsterdam", "阿姆斯特丹"),
        R("CH", "瑞士", "Switzerland", "瑞士", "switzerland", "zurich", "苏黎世", "蘇黎世"),
        R("SE", "瑞典", "Sweden", "瑞典", "sweden", "stockholm", "斯德哥尔摩", "斯德哥爾摩"),
        R("FI", "芬兰", "Finland", "芬兰", "芬蘭", "finland", "helsinki", "赫尔辛基", "赫爾辛基"),
        R("TR", "土耳其", "Türkiye", "土耳其", "turkey", "türkiye", "istanbul", "伊斯坦布尔", "伊斯坦布爾"),
        R("BR", "巴西", "Brazil", "巴西", "brazil", "sao paulo", "são paulo", "圣保罗", "聖保羅"),
        R("MY", "马来西亚", "Malaysia", "马来西亚", "馬來西亞", "大马", "malaysia", "kuala lumpur", "吉隆坡"),
        R("TH", "泰国", "Thailand", "泰国", "泰國", "thailand", "bangkok", "曼谷"),
        R("VN", "越南", "Vietnam", "越南", "vietnam", "ho chi minh", "hanoi", "胡志明", "河内"),
        R("PH", "菲律宾", "Philippines", "菲律宾", "菲律賓", "philippines", "manila", "马尼拉", "馬尼拉"),
        R("AE", "阿联酋", "United Arab Emirates", "阿联酋", "阿聯酋", "迪拜", "dubai", "united arab emirates"),
        R("AR", "阿根廷", "Argentina", "阿根廷", "argentina", "buenos aires"),
        R("IT", "意大利", "Italy", "意大利", "義大利", "italy", "milan", "rome", "米兰", "米蘭"),
        R("ES", "西班牙", "Spain", "西班牙", "spain", "madrid", "马德里", "馬德里"),
        R("PL", "波兰", "Poland", "波兰", "波蘭", "poland", "warsaw", "华沙", "華沙"),
        R("UA", "乌克兰", "Ukraine", "乌克兰", "烏克蘭", "ukraine", "kyiv"),
        R("MX", "墨西哥", "Mexico", "墨西哥", "mexico"),
        R("CL", "智利", "Chile", "智利", "chile", "santiago"),
        R("ZA", "南非", "South Africa", "南非", "south africa", "johannesburg"),
        R("IE", "爱尔兰", "Ireland", "爱尔兰", "愛爾蘭", "ireland", "dublin", "都柏林"),
        R("NO", "挪威", "Norway", "挪威", "norway", "oslo", "奥斯陆", "奧斯陸"),
        R("DK", "丹麦", "Denmark", "丹麦", "丹麥", "denmark", "copenhagen", "哥本哈根"),
        R("AT", "奥地利", "Austria", "奥地利", "奧地利", "austria", "vienna", "维也纳", "維也納"),
        R("BE", "比利时", "Belgium", "比利时", "比利時", "belgium", "brussels", "布鲁塞尔"),
        R("NZ", "新西兰", "New Zealand", "新西兰", "新西蘭", "纽西兰", "new zealand", "auckland", "奥克兰"),
        R("IL", "以色列", "Israel", "以色列", "israel", "tel aviv"),
        R("KZ", "哈萨克斯坦", "Kazakhstan", "哈萨克斯坦", "哈薩克斯坦", "kazakhstan"),
        R("LU", "卢森堡", "Luxembourg", "卢森堡", "盧森堡", "luxembourg"),
        R("CZ", "捷克", "Czechia", "捷克", "czech", "prague", "布拉格"),
        R("RO", "罗马尼亚", "Romania", "罗马尼亚", "羅馬尼亞", "romania", "bucharest"),
        R("PT", "葡萄牙", "Portugal", "葡萄牙", "portugal", "lisbon", "里斯本"),
        R("GR", "希腊", "Greece", "希腊", "希臘", "greece", "athens", "雅典"),
        R("HU", "匈牙利", "Hungary", "匈牙利", "hungary", "budapest", "布达佩斯"),
        R("SA", "沙特阿拉伯", "Saudi Arabia", "沙特", "沙特阿拉伯", "saudi arabia", "riyadh"),
        // Keep CN last so specific regions ("中国台湾", "中国香港", "上海-东京 IEPL") always match before Mainland China.
        R("CN", "中国大陆", "Mainland China", "中国大陆", "中國大陸", "大陆", "大陸", "回国", "回國", "mainland china", "china", "中国", "中國", "beijing", "shanghai", "guangzhou", "shenzhen", "hangzhou", "北京", "上海", "广州", "廣州", "深圳", "杭州")
    ];

    private static readonly FrozenSet<string> KnownCodes = CompiledRegions.Select(static r => r.Code).ToFrozenSet(StringComparer.Ordinal);
    private static readonly FrozenDictionary<string, CompiledRegion> RegionByCode = CompiledRegions.ToFrozenDictionary(static r => r.Code, StringComparer.Ordinal);

    // Exclude 2-letter codes that commonly collide with ordinary English words in node labels (still matched via flags/aliases/alpha-3).
    private static readonly FrozenSet<string> ExcludedAlpha2Tokens = FrozenSet.ToFrozenSet(["NO", "AT"], StringComparer.Ordinal);

    // ISO 3166-1 alpha-3 codes and unambiguous proxy/IATA codes (case-sensitive uppercase matching).
    private static readonly FrozenDictionary<string, string> Alpha3TokenMap = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["HKG"] = "HK", ["TWN"] = "TW", ["TPE"] = "TW", ["KHH"] = "TW", ["MAC"] = "MO", ["MFM"] = "MO",
        ["JPN"] = "JP", ["TYO"] = "JP", ["NRT"] = "JP", ["HND"] = "JP", ["OSA"] = "JP", ["KIX"] = "JP",
        ["SGP"] = "SG", ["SIN"] = "SG",
        ["USA"] = "US", ["LAX"] = "US", ["SJC"] = "US", ["SFO"] = "US", ["SEA"] = "US", ["NYC"] = "US", ["JFK"] = "US", ["ORD"] = "US", ["DFW"] = "US", ["IAD"] = "US", ["MIA"] = "US",
        ["KOR"] = "KR", ["ICN"] = "KR", ["SEL"] = "KR", ["GBR"] = "GB", ["LHR"] = "GB", ["LON"] = "GB",
        ["DEU"] = "DE", ["FRA"] = "FR", ["CDG"] = "FR", ["PAR"] = "FR", ["CAN"] = "CA", ["YYZ"] = "CA", ["YVR"] = "CA",
        ["AUS"] = "AU", ["SYD"] = "AU", ["MEL"] = "AU", ["RUS"] = "RU", ["MOW"] = "RU", ["IND"] = "IN", ["BOM"] = "IN",
        ["NLD"] = "NL", ["AMS"] = "NL", ["CHE"] = "CH", ["ZRH"] = "CH", ["SWE"] = "SE", ["ARN"] = "SE",
        ["FIN"] = "FI", ["HEL"] = "FI", ["TUR"] = "TR", ["IST"] = "TR", ["BRA"] = "BR", ["GRU"] = "BR", ["SAO"] = "BR",
        ["MYS"] = "MY", ["KUL"] = "MY", ["THA"] = "TH", ["BKK"] = "TH", ["VNM"] = "VN", ["SGN"] = "VN",
        ["PHL"] = "PH", ["MNL"] = "PH", ["IDN"] = "ID", ["CGK"] = "ID", ["ARE"] = "AE", ["UAE"] = "AE", ["DXB"] = "AE",
        ["ARG"] = "AR", ["EZE"] = "AR", ["ITA"] = "IT", ["MIL"] = "IT", ["ESP"] = "ES", ["MAD"] = "ES",
        ["POL"] = "PL", ["WAW"] = "PL", ["UKR"] = "UA", ["KBP"] = "UA", ["MEX"] = "MX", ["CHL"] = "CL", ["ZAF"] = "ZA",
        ["IRL"] = "IE", ["DUB"] = "IE", ["NOR"] = "NO", ["OSL"] = "NO", ["DNK"] = "DK", ["CPH"] = "DK",
        ["AUT"] = "AT", ["VIE"] = "AT", ["BEL"] = "BE", ["BRU"] = "BE", ["NZL"] = "NZ", ["AKL"] = "NZ",
        ["ISR"] = "IL", ["TLV"] = "IL", ["KAZ"] = "KZ", ["LUX"] = "LU", ["CZE"] = "CZ", ["PRG"] = "CZ",
        ["ROU"] = "RO", ["PRT"] = "PT", ["LIS"] = "PT", ["GRC"] = "GR", ["ATH"] = "GR", ["HUN"] = "HU", ["BUD"] = "HU",
        ["SAU"] = "SA", ["CHN"] = "CN"
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // Unambiguous alpha-3/alpha-2 codes safe to match case-insensitively (e.g. "Twn-01", "hkg01", "tw-01").
    private static readonly FrozenDictionary<string, string> CaseInsensitiveAlpha3Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["TWN"] = "TW", ["TPE"] = "TW", ["HKG"] = "HK", ["JPN"] = "JP", ["SGP"] = "SG", ["USA"] = "US",
        ["KOR"] = "KR", ["GBR"] = "GB", ["DEU"] = "DE", ["NLD"] = "NL", ["CHE"] = "CH", ["MYS"] = "MY",
        ["VNM"] = "VN", ["PHL"] = "PH", ["IDN"] = "ID", ["UKR"] = "UA", ["NZL"] = "NZ", ["CHN"] = "CN"
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> CaseInsensitiveAlpha2Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["HK"] = "HK", ["TW"] = "TW", ["JP"] = "JP", ["SG"] = "SG", ["KR"] = "KR", ["UK"] = "GB", ["GB"] = "GB"
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static string DetectRegion(ProxyNode node)
    {
        var name = node.Name ?? "";

        // Mainland China iOS/macOS hide TW flag emoji, so providers often substitute CN or prefix transit routes like "🇨🇳→🇭🇰".
        // Non-CN flag is authoritative immediately; CN flag defers to explicit non-CN text/tokens.
        var flag = TryExtractFlagRegion(name);
        if (flag != null && flag != "CN") return flag;

        Span<char> lowerStack = name.Length <= 256 ? stackalloc char[name.Length] : [];
        if (name.Length <= 256) name.AsSpan().ToLowerInvariant(lowerStack);
        ReadOnlySpan<char> lowerSpan = name.Length <= 256 ? lowerStack : name.ToLowerInvariant().AsSpan();

        if (TryMatchRegionFromName(name.AsSpan(), lowerSpan, includeMainlandChina: false) is { } nonCnMatch) return nonCnMatch;
        var serverCcTld = TryExtractServerCcTld(node.Server);
        if (serverCcTld != null && serverCcTld != "CN") return serverCcTld;
        if (flag == "CN") return "CN";
        if (TryMatchRegionFromName(name.AsSpan(), lowerSpan, includeMainlandChina: true) is { } cnMatch) return cnMatch;
        return serverCcTld == "CN" ? "CN" : OtherRegion;
    }

    private static bool ContainsRegionAlias(ReadOnlySpan<char> lowerText, in CompiledAlias alias)
    {
        var pattern = alias.Text.AsSpan();
        if (!alias.IsAscii) return lowerText.IndexOf(pattern, StringComparison.Ordinal) >= 0;

        var start = 0;
        while (start <= lowerText.Length - pattern.Length)
        {
            var rel = lowerText[start..].IndexOf(pattern, StringComparison.Ordinal);
            if (rel < 0) return false;
            var idx = start + rel;
            var endIdx = idx + pattern.Length;
            if ((idx == 0 || !IsAsciiLetter(lowerText[idx - 1])) && (endIdx >= lowerText.Length || !IsAsciiLetter(lowerText[endIdx])))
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
            if (includeMainlandChina ? region.Code != "CN" : region.Code == "CN") continue;
            foreach (ref readonly var alias in region.Aliases.AsSpan())
                if (ContainsRegionAlias(lower, in alias)) return region.Code;
        }

        var alpha3Lookup = Alpha3TokenMap.GetAlternateLookup<ReadOnlySpan<char>>();
        var alpha3CiLookup = CaseInsensitiveAlpha3Map.GetAlternateLookup<ReadOnlySpan<char>>();
        var alpha2CiLookup = CaseInsensitiveAlpha2Map.GetAlternateLookup<ReadOnlySpan<char>>();
        var knownLookup = KnownCodes.GetAlternateLookup<ReadOnlySpan<char>>();
        var excludedLookup = ExcludedAlpha2Tokens.GetAlternateLookup<ReadOnlySpan<char>>();

        string? hit3Upper = null, hit3Mixed = null, hit2Upper = null, hit2Mixed = null;
        var i = 0;
        var len = name.Length;
        while (i < len)
        {
            if (!char.IsAsciiLetter(name[i])) { i++; continue; }
            var start = i;
            var allUpper = true;
            while (i < len && char.IsAsciiLetter(name[i]))
            {
                if (!char.IsAsciiLetterUpper(name[i])) allUpper = false;
                i++;
            }
            var tokLen = i - start;
            if (tokLen is not (2 or 3) || (start > 0 && char.IsLetterOrDigit(name[start - 1])) || (i < len && char.IsLetter(name[i])))
                continue;

            var tok = name.Slice(start, tokLen);
            if (tokLen == 3)
            {
                if (allUpper && hit3Upper == null && alpha3Lookup.TryGetValue(tok, out var m3u) && (includeMainlandChina ? m3u == "CN" : m3u != "CN"))
                    return m3u;
                if (hit3Mixed == null && alpha3CiLookup.TryGetValue(tok, out var m3m) && (includeMainlandChina ? m3m == "CN" : m3m != "CN"))
                    hit3Mixed = m3m;
            }
            else
            {
                if (allUpper && hit2Upper == null)
                {
                    if (tok.SequenceEqual("UK")) { if (!includeMainlandChina) hit2Upper = "GB"; }
                    else if (!excludedLookup.Contains(tok) && knownLookup.TryGetValue(tok, out var canonical) &&
                             !(canonical == "CN" && IsCn2RouteTag(name, i)) && (includeMainlandChina ? canonical == "CN" : canonical != "CN"))
                        hit2Upper = canonical;
                }
                if (!includeMainlandChina && hit2Mixed == null && alpha2CiLookup.TryGetValue(tok, out var m2m))
                    hit2Mixed = m2m;
            }
        }
        return hit3Upper ?? hit3Mixed ?? hit2Upper ?? hit2Mixed;
    }

    // "CN2" followed by end or non-digit (e.g. "CN2-GIA", "CN2 GT") is China Telecom's overseas route tag.
    private static bool IsCn2RouteTag(ReadOnlySpan<char> text, int afterIdx) =>
        afterIdx < text.Length && text[afterIdx] == '2' && (afterIdx + 1 >= text.Length || !char.IsDigit(text[afterIdx + 1]));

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
        return upper.SequenceEqual("UK") ? "GB" : KnownCodes.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(upper, out var canonical) ? canonical : null;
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
                if (firstIndicator == null) firstIndicator = rune.Value;
                else
                {
                    var code = new string([(char)('A' + (firstIndicator.Value - 0x1F1E6)), (char)('A' + (rune.Value - 0x1F1E6))]);
                    if (code == "CN") sawCn = true;
                    else lastNonCn = code;
                    firstIndicator = null;
                }
            }
            else firstIndicator = null;
        }
        return lastNonCn ?? (sawCn ? "CN" : null);
    }

    public static List<string> FilterSmartRegionMembers(IReadOnlyList<ProxyNode> nodes, IReadOnlyList<string> proxyNames, IEnumerable<string>? selectedRegions)
    {
        var normalized = AppStore.NormalizeSmartRegions(selectedRegions);
        if (normalized.Count == 0) return [.. proxyNames];

        var allowed = normalized.ToHashSet(StringComparer.Ordinal);
        var filtered = new List<string>();
        var count = Math.Min(nodes.Count, proxyNames.Count);
        for (var i = 0; i < count; i++)
            if (allowed.Contains(DetectRegion(nodes[i]))) filtered.Add(proxyNames[i]);
        return filtered.Count > 0 ? filtered : [.. proxyNames];
    }

    public static string GetRegionLabel(string code, string language)
    {
        var upper = (code ?? OtherRegion).Trim().ToUpperInvariant();
        var isEn = string.Equals(language, "en", StringComparison.OrdinalIgnoreCase);
        if (upper == OtherRegion) return isEn ? "Other / Unrecognized" : "其他 / 未识别";
        return RegionByCode.TryGetValue(upper, out var def)
            ? (isEn ? $"{def.Code} · {def.EnName}" : $"{def.Code} · {def.ZhName}")
            : upper;
    }

    public static List<NodeRegionSummary> SummarizeRegions(IEnumerable<ProxyNode> nodes, string language)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var n in nodes) { var r = DetectRegion(n); counts[r] = counts.GetValueOrDefault(r) + 1; }
        return counts
            .OrderBy(static kv => kv.Key == OtherRegion ? 1 : 0)
            .ThenByDescending(static kv => kv.Value)
            .ThenBy(static kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new NodeRegionSummary { Code = kv.Key, Label = GetRegionLabel(kv.Key, language), Count = kv.Value })
            .ToList();
    }
}
