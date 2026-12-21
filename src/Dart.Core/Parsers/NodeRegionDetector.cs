using System.Collections.Frozen;
using System.Text;
using Dart.Core.Models;
using SC = System.StringComparer;

namespace Dart.Core.Parsers;

public static class NodeRegionDetector {
    public const string OtherRegion = "ZZ";
    private const StringComparison Ci = StringComparison.OrdinalIgnoreCase;
    private readonly record struct RegionDef(string Code, string Zh, string En, string[] Aliases);
    private readonly record struct AliasWord(string Text, string Code, int Rank);
    private readonly record struct PatternHit(string Text, string Code, int Rank);

    // Keep ID before IN ("印度尼西亚" vs "印度") and CN last so specific regions always win over Mainland China.
    private const string RegionSpec =
        "HK|中国香港|Hong Kong|香港,hong kong,hongkong;TW|中国台湾|Taiwan|台湾,台灣,台北,臺北,新北,台中,臺中,高雄,台南,臺南,彰化,桃园,桃園," +
        "taiwan,taipei,taichung,kaohsiung,hinet,chunghwa;MO|中国澳门|Macau|澳门,澳門,macau,macao;JP|日本|Japan|日本,japan,tokyo,osaka," +
        "东京,東京,大阪;SG|新加坡|Singapore|新加坡,狮城,獅城,singapore;US|美国|United States|美国,美國,united states,america,los angeles," +
        "san jose,san francisco,seattle,new york,silicon valley,dallas,chicago,miami,洛杉矶,洛杉磯,圣何塞,聖何塞,西雅图,西雅圖,纽约,紐約,硅谷;" +
        "KR|韩国|South Korea|韩国,韓國,南韩,南韓,korea,seoul,chuncheon,首尔,首爾,春川;GB|英国|United Kingdom|英国,英國,united kingdom," +
        "britain,london,伦敦,倫敦;DE|德国|Germany|德国,德國,germany,frankfurt,法兰克福,法蘭克福,柏林;FR|法国|France|法国,法國,france,paris,巴黎;" +
        "CA|加拿大|Canada|加拿大,canada,toronto,vancouver,montreal,多伦多,多倫多,温哥华,溫哥華,蒙特利尔;AU|澳大利亚|Australia|澳大利亚,澳大利亞," +
        "澳洲,australia,sydney,melbourne,悉尼,墨尔本,墨爾本;RU|俄罗斯|Russia|俄罗斯,俄羅斯,russia,moscow,莫斯科,圣彼得堡,聖彼得堡;" +
        "ID|印度尼西亚|Indonesia|印度尼西亚,印度尼西亞,印尼,indonesia,jakarta,雅加达,雅加達;IN|印度|India|印度,india,mumbai,孟买,孟買;" +
        "NL|荷兰|Netherlands|荷兰,荷蘭,netherlands,amsterdam,阿姆斯特丹;CH|瑞士|Switzerland|瑞士,switzerland,zurich,苏黎世,蘇黎世;" +
        "SE|瑞典|Sweden|瑞典,sweden,stockholm,斯德哥尔摩,斯德哥爾摩;FI|芬兰|Finland|芬兰,芬蘭,finland,helsinki,赫尔辛基,赫爾辛基;" +
        "TR|土耳其|Türkiye|土耳其,turkey,türkiye,istanbul,伊斯坦布尔,伊斯坦布爾;BR|巴西|Brazil|巴西,brazil,sao paulo,são paulo,圣保罗,聖保羅;" +
        "MY|马来西亚|Malaysia|马来西亚,馬來西亞,大马,malaysia,kuala lumpur,吉隆坡;TH|泰国|Thailand|泰国,泰國,thailand,bangkok,曼谷;" +
        "VN|越南|Vietnam|越南,vietnam,ho chi minh,hanoi,胡志明,河内;PH|菲律宾|Philippines|菲律宾,菲律賓,philippines,manila,马尼拉,馬尼拉;" +
        "AE|阿联酋|United Arab Emirates|阿联酋,阿聯酋,迪拜,dubai,united arab emirates;AR|阿根廷|Argentina|阿根廷,argentina,buenos aires;" +
        "IT|意大利|Italy|意大利,義大利,italy,milan,rome,米兰,米蘭;ES|西班牙|Spain|西班牙,spain,madrid,马德里,馬德里;" +
        "PL|波兰|Poland|波兰,波蘭,poland,warsaw,华沙,華沙;UA|乌克兰|Ukraine|乌克兰,烏克蘭,ukraine,kyiv;MX|墨西哥|Mexico|墨西哥,mexico;" +
        "CL|智利|Chile|智利,chile,santiago;ZA|南非|South Africa|南非,south africa,johannesburg;IE|爱尔兰|Ireland|爱尔兰,愛爾蘭,ireland," +
        "dublin,都柏林;NO|挪威|Norway|挪威,norway,oslo,奥斯陆,奧斯陸;DK|丹麦|Denmark|丹麦,丹麥,denmark,copenhagen,哥本哈根;" +
        "AT|奥地利|Austria|奥地利,奧地利,austria,vienna,维也纳,維也納;BE|比利时|Belgium|比利时,比利時,belgium,brussels,布鲁塞尔;" +
        "NZ|新西兰|New Zealand|新西兰,新西蘭,纽西兰,new zealand,auckland,奥克兰;IL|以色列|Israel|以色列,israel,tel aviv;" +
        "KZ|哈萨克斯坦|Kazakhstan|哈萨克斯坦,哈薩克斯坦,kazakhstan;LU|卢森堡|Luxembourg|卢森堡,盧森堡,luxembourg;" +
        "CZ|捷克|Czechia|捷克,czech,prague,布拉格;RO|罗马尼亚|Romania|罗马尼亚,羅馬尼亞,romania,bucharest;" +
        "PT|葡萄牙|Portugal|葡萄牙,portugal,lisbon,里斯本;GR|希腊|Greece|希腊,希臘,greece,athens,雅典;" +
        "HU|匈牙利|Hungary|匈牙利,hungary,budapest,布达佩斯;SA|沙特阿拉伯|Saudi Arabia|沙特,沙特阿拉伯,saudi arabia,riyadh;" +
        "CN|中国大陆|Mainland China|中国大陆,中國大陸,大陆,大陸,回国,回國,mainland china,china,中国,中國," +
        "beijing,shanghai,guangzhou,shenzhen,hangzhou,北京,上海,广州,廣州,深圳,杭州";
    private const string Alpha3Spec =
        "HK:HKG TW:TWN,TPE,KHH MO:MAC,MFM JP:JPN,TYO,NRT,HND,OSA,KIX SG:SGP,SIN US:USA,LAX,SJC,SFO,SEA,NYC,JFK,ORD,DFW,IAD,MIA " +
        "KR:KOR,ICN,SEL GB:GBR,LHR,LON DE:DEU FR:FRA,CDG,PAR CA:CAN,YYZ,YVR AU:AUS,SYD,MEL RU:RUS,MOW IN:IND,BOM NL:NLD,AMS " +
        "CH:CHE,ZRH SE:SWE,ARN FI:FIN,HEL TR:TUR,IST BR:BRA,GRU,SAO MY:MYS,KUL TH:THA,BKK VN:VNM,SGN PH:PHL,MNL ID:IDN,CGK " +
        "AE:ARE,UAE,DXB AR:ARG,EZE IT:ITA,MIL ES:ESP,MAD PL:POL,WAW UA:UKR,KBP MX:MEX CL:CHL ZA:ZAF IE:IRL,DUB NO:NOR,OSL " +
        "DK:DNK,CPH AT:AUT,VIE BE:BEL,BRU NZ:NZL,AKL IL:ISR,TLV KZ:KAZ LU:LUX CZ:CZE,PRG RO:ROU PT:PRT,LIS GR:GRC,ATH " +
        "HU:HUN,BUD SA:SAU CN:CHN";

    private static readonly FrozenDictionary<string, RegionDef> RegionByCode;
    private static readonly FrozenDictionary<char, PatternHit[]> NonAsciiByFirstChar;
    private static readonly string[] RegionCodes;
    private static readonly string?[] FlagTable = new string?[676], Alpha2UpperTable = new string?[676], Alpha2MixedTable = new string?[676];
    private static readonly AliasWord[]?[] WordByPrefix2 = new AliasWord[]?[676];
    private static readonly PatternHit[]?[] MultiByPrefix2 = new PatternHit[]?[676];
    private static readonly byte[] A3Table = new byte[17576];
    private static readonly ulong[] NonAsciiFirstBloom = new ulong[64];
    private static readonly int MinWordLen;
    private static readonly uint NonAsciiAsciiLetterMask;

    private static int A2Idx(char a, char b) => ((a & ~0x20) - 'A') * 26 + ((b & ~0x20) - 'A');
    private static int A3Idx(char a, char b, char c) => (((a & ~0x20) - 'A') * 26 + ((b & ~0x20) - 'A')) * 26 + ((c & ~0x20) - 'A');

    static NodeRegionDetector() {
        static void Add<TK, TV>(Dictionary<TK, List<TV>> d, TK k, TV v) where TK : notnull =>
            (d.TryGetValue(k, out var l) ? l : d[k] = []).Add(v);
        var regions = RegionSpec.Split(';').Select(static s => s.Split('|'))
            .Select(static p => new RegionDef(p[0], p[1], p[2], p[3].Split(','))).ToArray();
        RegionByCode = regions.ToFrozenDictionary(static r => r.Code, SC.Ordinal);
        RegionCodes = new string[regions.Length];
        var codeToIdx = new Dictionary<string, int>(regions.Length, SC.Ordinal);
        for (var rIdx = 0; rIdx < regions.Length; rIdx++) {
            var r = regions[rIdx]; RegionCodes[rIdx] = r.Code; codeToIdx[r.Code] = rIdx;
            var idx = A2Idx(r.Code[0], r.Code[1]);
            FlagTable[idx] = r.Code;
            if (r.Code is not ("NO" or "AT")) Alpha2UpperTable[idx] = r.Code;
        }
        FlagTable[A2Idx('U', 'K')] = Alpha2UpperTable[A2Idx('U', 'K')] = "GB";
        foreach (var k in "HK TW JP SG KR UK GB".Split(' ')) Alpha2MixedTable[A2Idx(k[0], k[1])] = k == "UK" ? "GB" : k;
        var a3Ci = "TWN TPE HKG JPN SGP USA KOR GBR DEU NLD CHE MYS VNM PHL IDN UKR NZL CHN".Split(' ').ToHashSet(SC.Ordinal);
        foreach (var e in Alpha3Spec.Split(' ')) {
            var c = e.IndexOf(':'); var ci = codeToIdx[e[..c]];
            foreach (var t in e[(c + 1)..].Split(','))
                A3Table[A3Idx(t[0], t[1], t[2])] = (byte)((ci + 1) | (a3Ci.Contains(t) ? 0x80 : 0));
        }
        HashSet<string> wordsSeen = new(SC.OrdinalIgnoreCase);
        Dictionary<int, List<AliasWord>> wordsByP2 = []; Dictionary<int, List<PatternHit>> multiByP2 = [];
        Dictionary<char, List<PatternHit>> nonAscii = []; var minW = int.MaxValue;
        for (var rank = 0; rank < regions.Length; rank++)
            foreach (var a in regions[rank].Aliases)
                if (!Ascii.IsValid(a)) {
                    var fc = char.ToLowerInvariant(a[0]);
                    if (fc < 0x80 && char.IsAsciiLetterLower(fc)) NonAsciiAsciiLetterMask |= 1u << (fc - 'a');
                    NonAsciiFirstBloom[(fc & 4095) >> 6] |= 1UL << (fc & 63);
                    Add(nonAscii, fc, new(a, regions[rank].Code, rank));
                }
                else if (a.IndexOf(' ') >= 0) Add(multiByP2, A2Idx(a[0], a[1]), new(a, regions[rank].Code, rank));
                else if (wordsSeen.Add(a)) {
                    if (a.Length < minW) minW = a.Length;
                    Add(wordsByP2, A2Idx(a[0], a[1]), new(a, regions[rank].Code, rank));
                }
        MinWordLen = minW == int.MaxValue ? 2 : minW;
        foreach (var (k, l) in wordsByP2) WordByPrefix2[k] = [.. l];
        foreach (var (k, l) in multiByP2) MultiByPrefix2[k] = [.. l];
        NonAsciiByFirstChar = nonAscii.ToFrozenDictionary(static kv => kv.Key, static kv => kv.Value.ToArray());
    }

    public static string DetectRegion(ProxyNode node) {
        var name = node.Name ?? ""; var span = name.AsSpan();
        var isAscii = Ascii.IsValid(span);
        var flag = !isAscii && span.IndexOf('\uD83C') >= 0 ? TryExtractFlagRegion(span) : null;
        if (flag != null && flag != "CN") return flag;
        var (nonCn, hasCn) = ScanName(span, isAscii);
        if (nonCn != null) return nonCn;
        var cc = TryExtractServerCcTld(node.Server);
        return cc != null && cc != "CN" ? cc : (flag == "CN" || hasCn || cc == "CN") ? "CN" : OtherRegion;
    }

    private static (string? NonCn, bool HasCn) ScanName(ReadOnlySpan<char> name, bool isAscii) {
        string? bestAlias = null, hit3U = null, hit3M = null, hit2U = null, hit2M = null;
        int bestRank = int.MaxValue; var hasCn = false;
        void Record(string c, int r) { if (c == "CN") hasCn = true; else if (r < bestRank) { bestRank = r; bestAlias = c; } }
        if (!isAscii)
            for (var i = 0; i < name.Length; i++) {
                var ch = name[i];
                if (ch < 0x80) {
                    var bit = (uint)((ch | 0x20) - 'a');
                    if (bit >= 26 || (NonAsciiAsciiLetterMask & (1u << (int)bit)) == 0) continue;
                    ch = (char)(ch | 0x20);
                } else if (ch < 0x2E80) ch = char.ToLowerInvariant(ch);
                if ((NonAsciiFirstBloom[(ch & 4095) >> 6] & (1UL << (ch & 63))) != 0 &&
                    NonAsciiByFirstChar.TryGetValue(ch, out var bucket))
                    foreach (ref readonly var pat in bucket.AsSpan())
                        if (name[i..].StartsWith(pat.Text, Ci)) { Record(pat.Code, pat.Rank); if (bestRank == 0) return (bestAlias, false); }
            }
        for (var i = 0; i < name.Length;) {
            if (!char.IsAsciiLetter(name[i])) { i++; continue; }
            int start = i; var allUpper = true;
            while (i < name.Length && char.IsAsciiLetter(name[i])) { if (!char.IsAsciiLetterUpper(name[i])) allUpper = false; i++; }
            var tok = name[start..i];
            if (tok.Length < 2) continue;
            var p2 = A2Idx(tok[0], tok[1]);
            if (tok.Length >= MinWordLen && WordByPrefix2[p2] is { } wb)
                for (var j = 0; j < wb.Length; j++) {
                    ref readonly var w = ref wb[j];
                    if (w.Text.Length == tok.Length && tok.Equals(w.Text, Ci)) {
                        Record(w.Code, w.Rank); if (bestRank == 0) return (bestAlias, false); break;
                    }
                }
            if (i < name.Length && name[i] == ' ' && MultiByPrefix2[p2] is { } mb)
                for (var j = 0; j < mb.Length; j++) {
                    ref readonly var pat = ref mb[j]; var end = start + pat.Text.Length;
                    if ((pat.Code == "CN" ? !hasCn : pat.Rank < bestRank) && end <= name.Length &&
                        name[start..end].Equals(pat.Text, Ci) && (end == name.Length || !char.IsAsciiLetter(name[end]))) {
                        Record(pat.Code, pat.Rank); if (bestRank == 0) return (bestAlias, false);
                    }
                }
            if (bestAlias != null || tok.Length is not (2 or 3) || (start > 0 && char.IsLetterOrDigit(name[start - 1])) ||
                (i < name.Length && char.IsLetter(name[i]))) continue;
            if (tok.Length == 3) {
                var e = A3Table[p2 * 26 + ((tok[2] & ~0x20) - 'A')];
                if (e != 0) {
                    var code = RegionCodes[(e & 0x7F) - 1];
                    if (allUpper) { if (code == "CN") hasCn = true; else hit3U ??= code; }
                    if ((e & 0x80) != 0) { if (code == "CN") hasCn = true; else hit3M ??= code; }
                }
            }
            else {
                if (allUpper && Alpha2UpperTable[p2] is { } canon) {
                    var isCn2 = canon == "CN" && i < name.Length && name[i] == '2' && (i + 1 >= name.Length || !char.IsDigit(name[i + 1]));
                    if (!isCn2) { if (canon == "CN") hasCn = true; else hit2U ??= canon; }
                }
                if (hit2M == null && Alpha2MixedTable[p2] is { } m2m) hit2M = m2m;
            }
        }
        return (bestAlias ?? hit3U ?? hit3M ?? hit2U ?? hit2M, hasCn);
    }

    private static string? TryExtractServerCcTld(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.AsSpan().Trim().TrimEnd('.'); var dot = s.LastIndexOf('.');
        return s.Length >= 4 && dot >= 1 && s.Length - dot - 1 == 2 && char.IsAsciiLetter(s[dot + 1]) && char.IsAsciiLetter(s[dot + 2])
            ? FlagTable[A2Idx(s[dot + 1], s[dot + 2])] : null;
    }

    private static string? TryExtractFlagRegion(ReadOnlySpan<char> text) {
        string? lastNonCn = null; var sawCn = false;
        for (var i = 0; i + 3 < text.Length;) {
            var rel = text[i..].IndexOf('\uD83C');
            if (rel < 0) break;
            i += rel;
            if (i + 3 >= text.Length) break;
            if (text[i + 1] is >= '\uDDE6' and <= '\uDDFF' && text[i + 2] == '\uD83C' && text[i + 3] is >= '\uDDE6' and <= '\uDDFF') {
                var c = FlagTable[(text[i + 1] - '\uDDE6') * 26 + (text[i + 3] - '\uDDE6')];
                if (c == "CN") sawCn = true; else if (c != null) lastNonCn = c;
                i += 4;
            } else i++;
        }
        return lastNonCn ?? (sawCn ? "CN" : null);
    }

    public static List<string> NormalizeSmartRegions(IEnumerable<string>? regions) => regions == null ? [] :
        [.. regions.Where(static r => !string.IsNullOrWhiteSpace(r)).Select(static r => r.Trim().ToUpperInvariant())
            .Where(static r => r.Length == 2 && char.IsAsciiLetterUpper(r[0]) && char.IsAsciiLetterUpper(r[1]))
            .Distinct(SC.Ordinal).OrderBy(static r => r, SC.Ordinal).Take(64)];

    public static List<string> FilterSmartRegionMembers(
        IReadOnlyList<ProxyNode> nodes, IReadOnlyList<string> proxyNames, IEnumerable<string>? selectedRegions) {
        if (NormalizeSmartRegions(selectedRegions) is not { Count: > 0 } norm) return [.. proxyNames];
        var allowed = norm.ToHashSet(SC.Ordinal); List<string> filtered = [];
        for (int i = 0, n = Math.Min(nodes.Count, proxyNames.Count); i < n; i++)
            if (allowed.Contains(DetectRegion(nodes[i]))) filtered.Add(proxyNames[i]);
        return filtered.Count > 0 ? filtered : [.. proxyNames];
    }

    public static string GetRegionLabel(string code, string language) {
        var up = (code ?? OtherRegion).Trim().ToUpperInvariant(); var isEn = string.Equals(language, "en", Ci);
        return up == OtherRegion ? (isEn ? "Other / Unrecognized" : "其他 / 未识别")
            : RegionByCode.TryGetValue(up, out var d) ? (isEn ? $"{d.Code} · {d.En}" : $"{d.Code} · {d.Zh}") : up;
    }

    public static List<NodeRegionSummary> SummarizeRegions(IEnumerable<ProxyNode> nodes, string lang) =>
        nodes.GroupBy(DetectRegion, SC.Ordinal).OrderBy(static g => g.Key == OtherRegion ? 1 : 0)
            .ThenByDescending(static g => g.Count()).ThenBy(static g => g.Key, SC.Ordinal)
            .Select(g => new NodeRegionSummary { Code = g.Key, Label = GetRegionLabel(g.Key, lang), Count = g.Count() }).ToList();
}
