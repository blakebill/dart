using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;
using static Dart.Core.Models.Rt;
using SC = System.StringComparer;

namespace Dart.Core.Parsers;

public sealed class ParsedSubscriptionResult {
    public string Format { get; init; } = "unknown"; public YamlDiagnostic? YamlSyntaxError { get; init; }
    public List<ProxyNode> Nodes { get; init; } = [];
    public List<PolicyGroup> PolicyGroups { get; init; } = []; public List<string> ClashRules { get; init; } = [];
    public Dictionary<string, RuleProviderDef> ClashRuleProviders { get; init; } = new(SC.Ordinal);
    public Dictionary<string, Dictionary<string, JsonElement>> ClashProxyProviders { get; init; } = new(SC.Ordinal);
    public Dictionary<string, List<string>> ClashHosts { get; init; } = new(SC.Ordinal);
    public ProfileDnsConfig? ClashDns { get; init; }
    public NodeDropDiagnostics Diagnostics { get; init; } = new() { Source = "import" };
}

public sealed class FetchedSubscriptionResult {
    public string Raw { get; init; } = "";
    public ParsedSubscriptionResult Parsed { get; init; } = new();
    public SubscriptionUserInfo? UserInfo { get; init; }
    public string? ProfileName { get; init; }
    public int? UpdateIntervalMinutes { get; init; }
    public string? WebPageUrl { get; init; }
    public string? UserAgent { get; init; }
}

public static class SubscriptionService {
    public const int MaxSubscriptionBytes = 32 * 1024 * 1024;
    private const StringComparison Ord = StringComparison.Ordinal;
    private static readonly HttpClient DirectClient = new(CreateHttpHandler(0)) {
        Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = MaxSubscriptionBytes
    };
    // External subscription panels require Clash Meta/Verge UAs for VLESS Reality/Hy2/TUIC/AnyTLS; browser UA is fallback.
    private static readonly string[] SubscriptionUserAgents = [
        "clash-verge/v2.2.3", "mihomo/1.19.10", "ClashMetaForAndroid/2.11.5.Meta", "clash.meta",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36" ];

    public static string? NormalizeKnownUserAgent(string? userAgent) {
        if (string.IsNullOrWhiteSpace(userAgent)) return null;
        var trimmed = userAgent.Trim();
        foreach (var known in SubscriptionUserAgents)
            if (string.Equals(known, trimmed, Ord)) return known;
        return null;
    }

    private static SocketsHttpHandler CreateHttpHandler(int proxyPort) => new() {
        AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = true, MaxAutomaticRedirections = 5,
        ConnectTimeout = TimeSpan.FromSeconds(15), UseProxy = proxyPort > 0,
        Proxy = proxyPort > 0 ? new WebProxy($"http://127.0.0.1:{proxyPort}") : null,
        PooledConnectionLifetime = proxyPort > 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(2)
    };
    private static Uri ParseHttpUri(string url, string label) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
            ? u : throw new ArgumentException($"{label} must begin with http:// or https://.");
    private static bool HasFastClashKey(string text) {
        foreach (var raw in text.AsSpan().EnumerateLines()) {
            var l = raw.TrimStart();
            if ((l.StartsWith("proxies", Ord) ? l[7..] : l.StartsWith("proxy-providers", Ord) ? l[15..] : [])
                .TrimStart() is [':', ..]) return true;
        }
        return false;
    }

    public static void DeduplicateNodeNames(IList<ProxyNode> nodes) {
        HashSet<string> used = new(nodes.Count, SC.Ordinal); Dictionary<string, int> next = new(nodes.Count, SC.Ordinal);
        for (var i = 0; i < nodes.Count; i++) {
            var n = string.IsNullOrWhiteSpace(nodes[i].Name)
                ? $"{(string.IsNullOrWhiteSpace(nodes[i].Type) ? "node" : nodes[i].Type)} {i + 1}" : nodes[i].Name.Trim();
            nodes[i].Name = ProxyProtocolCatalog.AllocateUniqueNodeName(n, used, next);
        }
    }
    public static async Task<ParsedSubscriptionResult> ParseContentAsync(string rawText, CancellationToken ct = default) =>
        (rawText ?? "") is var t && (t.Length >= 65_536 || Encoding.UTF8.GetByteCount(t) >= 128 * 1024)
            ? await Task.Run(() => ParseContent(t), ct).ConfigureAwait(false) : ParseContent(t);

    public static bool IsNonYamlSubscriptionContent(string? rawText) {
        if (string.IsNullOrWhiteSpace(rawText)) return false;
        rawText = rawText.TrimStart('\uFEFF');
        if (HasFastClashKey(rawText)) return false;
        var hasDec = TryMaybeBase64Decode(rawText, out var dec);
        if (hasDec && HasFastClashKey(dec)) return false;
        var links = ShareLinkParser.ParseSubscriptionLinks(hasDec ? dec : rawText, alreadyDecoded: hasDec);
        return links.Count > 0 || hasDec;
    }

    public static ParsedSubscriptionResult ParseContent(string rawText) {
        if (string.IsNullOrWhiteSpace(rawText)) return new() { Format = "empty" };
        rawText = rawText.TrimStart('\uFEFF'); var hasDec = TryMaybeBase64Decode(rawText, out var dec);
        string[] cands = hasDec ? [rawText, dec] : [rawText]; var fast = new bool[cands.Length];
        YamlDiagnostic? firstYamlError = null;
        static ParsedSubscriptionResult ToClash(ParsedClashDocument c) => new() {
            Format = "clash", Nodes = c.Nodes, PolicyGroups = c.PolicyGroups, ClashRules = c.Rules, ClashHosts = c.Hosts,
            ClashRuleProviders = c.RuleProviders, ClashProxyProviders = c.ProxyProviders, ClashDns = c.Dns,
            Diagnostics = c.Diagnostics
        };
        for (var i = 0; i < cands.Length; i++) {
            if (!HasFastClashKey(cands[i])) continue;
            fast[i] = true;
            var cl = ClashYamlParser.Parse(cands[i]);
            if (cl.IsClash && (cl.Nodes.Count > 0 || cl.ProxyProviders.Count > 0)) return ToClash(cl);
            firstYamlError ??= cl.SyntaxError;
        }
        var (links, linkDiag) = ShareLinkParser.ParseSubscriptionLinksWithDiagnostics(hasDec ? dec : rawText, alreadyDecoded: hasDec);
        if (links.Count > 0) { DeduplicateNodeNames(links); return new() { Format = "links", Nodes = links, Diagnostics = linkDiag }; }
        for (var i = 0; i < cands.Length; i++) {
            if (fast[i]) continue;
            var c = ClashYamlParser.Parse(cands[i]);
            if (c.Nodes.Count > 0 || c.ProxyProviders.Count > 0) return ToClash(c);
            firstYamlError ??= c.SyntaxError;
        }
        return new() { Format = "unknown", Diagnostics = linkDiag, YamlSyntaxError = firstYamlError };
    }

    public static Task<FetchedSubscriptionResult> FetchSubscriptionAsync(
        string url, int proxyPort, CancellationToken ct = default, int fallbackProxyPort = 0) =>
        FetchSubscriptionAsync(url, proxyPort, ct, fallbackProxyPort, preferredUserAgent: null, preferredFormat: null);

    public static async Task<FetchedSubscriptionResult> FetchSubscriptionAsync(
        string url, int proxyPort, CancellationToken ct, int fallbackProxyPort,
        string? preferredUserAgent, string? preferredFormat = null) {
        var uri = ParseHttpUri(url, "Subscription URL");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromSeconds(45));
        int? altPort = proxyPort > 0 ? 0 : (fallbackProxyPort > 0 ? fallbackProxyPort : null);
        var prefUa = NormalizeKnownUserAgent(preferredUserAgent);
        var (clash, links, err, tryAlt) = await TryFetchOnRouteAsync(uri, proxyPort, cts.Token, ct, prefUa, preferredFormat).ConfigureAwait(false);
        if (clash != null) return clash;
        if (links == null && tryAlt && altPort.HasValue && !cts.IsCancellationRequested) {
            var (ac, al, ae, _) = await TryFetchOnRouteAsync(uri, altPort.Value, cts.Token, ct, prefUa, preferredFormat).ConfigureAwait(false);
            if (ac != null) return ac; links ??= al; err = ae ?? err;
        }
        return links ?? throw (err ?? new InvalidDataException(
            "Subscription response did not contain any valid Clash config or proxy links."));
    }
    private static async Task<(FetchedSubscriptionResult? Clash, FetchedSubscriptionResult? Links, Exception? Error, bool TryAlt)>
        TryFetchOnRouteAsync(Uri uri, int routePort, CancellationToken overallCt, CancellationToken userCt,
            string? preferredUserAgent = null, string? preferredFormat = null) {
        FetchedSubscriptionResult? linksFb = null; Exception? lastErr = null; bool tryAlt = false; int linksHits = 0;
        var hasSavedPreference = preferredUserAgent != null
            && (string.Equals(preferredFormat, "links", IC) || string.Equals(preferredFormat, "clash", IC));
        var totalAttempts = preferredUserAgent != null ? SubscriptionUserAgents.Length + 1 : SubscriptionUserAgents.Length;
        for (var i = 0; i < totalAttempts; i++) {
            string ua;
            bool isPreferredAttempt;
            if (preferredUserAgent != null) {
                if (i == 0) { ua = preferredUserAgent; isPreferredAttempt = hasSavedPreference; } else {
                    ua = SubscriptionUserAgents[i - 1];
                    if (Eq(ua, preferredUserAgent)) continue;
                    isPreferredAttempt = false;
                }
            } else {
                ua = SubscriptionUserAgents[i];
                isPreferredAttempt = false;
            }
            if (linksFb != null && ua.StartsWith("Mozilla/5.0", Ord)) break;
            if (overallCt.IsCancellationRequested) { userCt.ThrowIfCancellationRequested(); lastErr ??= new TimeoutException("Timed out fetching subscription."); break; }
            try {
                var r = await ExecuteGetAsync(uri, ua, routePort, overallCt).ConfigureAwait(false);
                if (r.StatusCode is < 200 or >= 300) {
                    lastErr = new HttpRequestException($"Subscription server returned HTTP {r.StatusCode}.");
                    if (isPreferredAttempt || r.StatusCode is 400 or 401 or 403 or 406) { tryAlt = true; continue; }
                    if (r.StatusCode is >= 500 or 407) tryAlt = true; break;
                }
                var parsed = await ParseContentAsync(r.Body, userCt).ConfigureAwait(false);
                var cur = new FetchedSubscriptionResult {
                    Raw = r.Body, Parsed = parsed, UserInfo = r.UserInfo,
                    ProfileName = r.ProfileName, UpdateIntervalMinutes = r.UpdateIntervalMinutes, WebPageUrl = r.WebPageUrl,
                    UserAgent = ua
                };
                if (parsed.Format == "clash" && (parsed.Nodes.Count > 0 || parsed.ClashProxyProviders.Count > 0))
                    return (cur, linksFb, null, false);
                if (parsed.Format == "links" && parsed.Nodes.Count > 0) {
                    if (isPreferredAttempt) return (null, cur, null, false);
                    linksFb ??= cur;
                    if (++linksHits >= 2) break;
                } else tryAlt = true;
            } catch (OperationCanceledException) when (userCt.IsCancellationRequested) { throw; } catch (OperationCanceledException) {
                lastErr = new TimeoutException("Timed out fetching subscription."); tryAlt = true;
                if (isPreferredAttempt) continue;
                break;
            } catch (TimeoutException ex) {
                lastErr = ex; tryAlt = true;
                if (isPreferredAttempt) continue;
                break;
            } catch (Exception ex) { lastErr = ex; tryAlt = true; break; }
        }
        return (null, linksFb, lastErr, tryAlt);
    }

    public static async Task<List<string>> FetchRemoteRuleSetAsync(
        string url, string target, int proxyPort, CancellationToken ct = default) {
        var uri = ParseHttpUri(url, "Remote rule URL"); const string ua = "clash-verge/v2.0.2";
        HttpGetResponse resp = default; var ok = false;
        if (proxyPort > 0) try {
                var p = await ExecuteGetAsync(uri, ua, proxyPort, ct).ConfigureAwait(false);
                if (p.StatusCode is not (>= 500 or 407)) { resp = p; ok = true; }
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch { }
        if (!ok) resp = await ExecuteGetAsync(uri, ua, 0, ct).ConfigureAwait(false);
        if (resp.StatusCode is < 200 or >= 300) throw new HttpRequestException($"Rule-set server returned HTTP {resp.StatusCode}.");
        return LocalRulesEngine.RuleListToClashRules(resp.Body ?? "", target) is { Count: > 0 } rules
            ? rules : throw new InvalidDataException("Remote rule-set response did not contain any valid rules.");
    }

    internal readonly record struct HttpGetResponse(
        string Body, SubscriptionUserInfo? UserInfo, string? ProfileName,
        int? UpdateIntervalMinutes, string? WebPageUrl, int StatusCode);

    private static readonly string[] StrippedConfigExtensions = [".yaml", ".yml", ".txt", ".conf"];

    public static string? ParseContentDispositionFilename(string? headerValue) {
        if (string.IsNullOrWhiteSpace(headerValue)) return null;
        string? extCandidate = null, plainCandidate = null;
        var span = headerValue.AsSpan();
        var i = 0;
        while (i < span.Length) {
            var start = i;
            var inQuotes = false;
            var escaped = false;
            while (i < span.Length) {
                var ch = span[i];
                if (escaped) { escaped = false; i++; continue; }
                if (inQuotes && ch == '\\') { escaped = true; i++; continue; }
                if (ch == '"') { inQuotes = !inQuotes; i++; continue; }
                if (!inQuotes && ch == ';') break;
                i++;
            }
            var segment = span[start..i].Trim();
            if (i < span.Length && span[i] == ';') i++;
            var eq = segment.IndexOf('=');
            if (eq <= 0) continue;
            var key = segment[..eq].Trim();
            var rawVal = segment[(eq + 1)..].Trim();
            if (rawVal.IsEmpty) continue;
            if (key.Equals("filename*", StringComparison.OrdinalIgnoreCase)) {
                var v = UnwrapQuotes(rawVal);
                var q1 = v.IndexOf('\'');
                if (q1 >= 0) {
                    var q2 = v.IndexOf('\'', q1 + 1);
                    if (q2 >= 0) v = v[(q2 + 1)..];
                }
                extCandidate ??= SanitizeProfileFilename(UnescapePercentEncoded(v));
            } else if (key.Equals("filename", StringComparison.OrdinalIgnoreCase)) {
                var v = UnwrapQuotes(rawVal);
                if (v.Contains('%')) v = UnescapePercentEncoded(v);
                plainCandidate ??= SanitizeProfileFilename(v);
            }
        }
        return extCandidate ?? plainCandidate;
    }

    private static string UnwrapQuotes(ReadOnlySpan<char> raw) {
        if (raw.Length < 2 || raw[0] != '"' || raw[^1] != '"') return raw.ToString();
        var inner = raw[1..^1];
        if (inner.IndexOf('\\') < 0) return inner.ToString();
        var sb = new StringBuilder(inner.Length);
        for (var j = 0; j < inner.Length; j++) {
            if (inner[j] == '\\' && j + 1 < inner.Length && inner[j + 1] is '"' or '\\') j++;
            sb.Append(inner[j]);
        }
        return sb.ToString();
    }

    private static string UnescapePercentEncoded(string value) {
        if (string.IsNullOrEmpty(value) || !value.Contains('%')) return value;
        try { return Uri.UnescapeDataString(value); } catch { return value; }
    }

    private static string? SanitizeProfileFilename(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        var lastSep = s.LastIndexOfAny(['/', '\\']);
        if (lastSep >= 0) s = s[(lastSep + 1)..];
        if (s.IndexOfAny(['\r', '\n', '\0']) >= 0 || s.Any(char.IsControl)) {
            var sb = new StringBuilder(s.Length);
            foreach (var c in s) if (!char.IsControl(c)) sb.Append(c);
            s = sb.ToString();
        }
        s = s.Trim();
        foreach (var ext in StrippedConfigExtensions) {
            if (s.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) {
                s = s[..^ext.Length].Trim();
                break;
            }
        }
        return s.Length == 0 || s is "." or ".." ? null : s;
    }

    public static int? ParseProfileUpdateIntervalMinutes(string? headerValue) {
        if (string.IsNullOrWhiteSpace(headerValue)) return null;
        if (!double.TryParse(headerValue.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var hours)
            || !double.IsFinite(hours) || hours <= 0) return null;
        if (hours >= AppConstants.MaxAutoUpdateMinutes / 60.0) return AppConstants.MaxAutoUpdateMinutes;
        var mins = Math.Round(hours * 60.0, MidpointRounding.AwayFromZero);
        if (mins < 1) return null;
        return mins >= AppConstants.MaxAutoUpdateMinutes ? AppConstants.MaxAutoUpdateMinutes : (int)mins;
    }

    public static string? ParseProfileWebPageUrl(string? headerValue) {
        if (string.IsNullOrWhiteSpace(headerValue)) return null;
        var trimmed = headerValue.Trim();
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrWhiteSpace(uri.Host)
            ? uri.AbsoluteUri : null;
    }

    public static SubscriptionUserInfo? ParseSubscriptionUserInfo(string? headerValue) {
        if (string.IsNullOrWhiteSpace(headerValue)) return null;
        long? upload = null, download = null, total = null, expire = null;
        foreach (var part in headerValue.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (part.IndexOf('=') is not (> 0 and var eq) || !double.TryParse(
                    part[(eq + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var num) ||
                !double.IsFinite(num) || num < 0) continue;
            var val = Math.Floor(num) is var fl && fl >= 9223372036854775808.0 ? long.MaxValue : (long)fl;
            switch (part[..eq].Trim().ToLowerInvariant()) {
                case "upload": upload = val; break;
                case "download": download = val; break;
                case "total": total = val; break;
                case "expire": expire = val; break;
            }
        }
        return upload == null && download == null && total == null && expire == null
            ? null : new() { Upload = upload, Download = download, Total = total, Expire = expire };
    }
    internal static Task<HttpGetResponse> ExecuteGetForTestAsync(
        Uri uri, string userAgent, int proxyPort, int bodyReadTimeoutMs, CancellationToken ct) =>
        ExecuteGetAsync(uri, userAgent, proxyPort, ct, bodyReadTimeoutMs);
    private static async Task<HttpGetResponse> ExecuteGetAsync(
        Uri uri, string userAgent, int proxyPort, CancellationToken ct, int? bodyReadTimeoutMs = null) {
        using var owned = proxyPort > 0 ? new HttpClient(CreateHttpHandler(proxyPort), true) { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = MaxSubscriptionBytes } : null;
        var (readTo, totalTo) = (TimeSpan.FromMilliseconds(bodyReadTimeoutMs ?? 15_000),
            TimeSpan.FromMilliseconds(bodyReadTimeoutMs.HasValue ? Math.Max(bodyReadTimeoutMs.Value * 2, 1000) : 25_000));
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("User-Agent", userAgent); req.Headers.TryAddWithoutValidation("Accept", "*/*");
        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct); totalCts.CancelAfter(totalTo);
        try {
            using var resp = await (owned ?? DirectClient)
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, totalCts.Token).ConfigureAwait(false);
            var ui = resp.Headers.TryGetValues("subscription-userinfo", out var v)
                ? ParseSubscriptionUserInfo(v.FirstOrDefault()) : null;
            var cdRaw = resp.Content.Headers.TryGetValues("Content-Disposition", out var cdVals)
                ? cdVals.FirstOrDefault()
                : (resp.Headers.TryGetValues("Content-Disposition", out var cdHdrVals) ? cdHdrVals.FirstOrDefault() : null);
            var profileName = ParseContentDispositionFilename(cdRaw);
            var updateIntervalMins = resp.Headers.TryGetValues("profile-update-interval", out var ivVals)
                ? ParseProfileUpdateIntervalMinutes(ivVals.FirstOrDefault()) : null;
            var webPageUrl = resp.Headers.TryGetValues("profile-web-page-url", out var wpVals)
                ? ParseProfileWebPageUrl(wpVals.FirstOrDefault()) : null;
            await using var stream = await resp.Content.ReadAsStreamAsync(totalCts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream(); using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(totalCts.Token);
            var buf = ArrayPool<byte>.Shared.Rent(32768);
            try {
                for (int read; ; ms.Write(buf, 0, read)) {
                    chunkCts.CancelAfter(readTo);
                    if ((read = await stream.ReadAsync(buf.AsMemory(0, 32768), chunkCts.Token).ConfigureAwait(false)) <= 0) break;
                    if (ms.Length + read > MaxSubscriptionBytes) throw new InvalidDataException("Response exceeds 32 MB limit.");
                }
            } finally { ArrayPool<byte>.Shared.Return(buf); }
            return new(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), ui,
                profileName, updateIntervalMins, webPageUrl, (int)resp.StatusCode);
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"Timed out reading response from {uri.Host}."); }
    }

    public static string NormalizeEditorLineEndings(string? raw) =>
        string.IsNullOrEmpty(raw) ? "" : !raw.Contains('\r') ? raw : raw.Replace("\r\n", "\n").Replace('\r', '\n');
    private static bool IsAsciiPrint(ReadOnlySpan<char> s) => s.IndexOfAnyExceptInRange('\u0020', '\u007E') < 0;
    private static void AdvanceVisualCluster(ReadOnlySpan<char> s, ref int i, ref int col) {
        var n = StringInfo.GetNextTextElementLength(s[i..]);
        var cl = s.Slice(i, n);
        i += n;
        col += cl[0] <= 0x7F && !cl.Contains('\u20E3') ? 1 : 2;
    }
    private static (int Idx, int Prev, int Col) StepVisual(ReadOnlySpan<char> s, int maxIdx, long maxCol) {
        int i = 0, prev = 0, col = 0;
        while (i < maxIdx && col < maxCol) { prev = i; AdvanceVisualCluster(s, ref i, ref col); }
        return (i, prev, col);
    }
    public static int MeasureVisualCols(string? line) => CharOffsetToVisualCol(line, int.MaxValue);
    public static string SliceVisualCols(string? line, int startCol, int maxCols) =>
        SliceVisualCols(line, startCol, maxCols, out _, out _);
    public static string SliceVisualCols(string? line, int startCol, int maxCols, out int startChar, out int endChar) {
        if (string.IsNullOrEmpty(line) || maxCols <= 0 || (startCol > 0 && 2L * line.Length <= startCol)) { startChar = endChar = line?.Length ?? 0; return ""; }
        var span = line.AsSpan(); var sc = Math.Max(0, startCol);
        if (IsAsciiPrint(span)) {
            if (sc >= span.Length) { startChar = endChar = span.Length; return ""; }
            startChar = sc; endChar = (int)Math.Min((long)sc + maxCols, span.Length);
            return startChar == 0 && endChar == span.Length ? line : line[startChar..endChar];
        }
        var (i, _, col) = StepVisual(span, span.Length, sc); if (i >= span.Length) { startChar = endChar = span.Length; return ""; }
        startChar = i;
        for (var endCol = (long)sc + maxCols; i < span.Length && col < endCol;) AdvanceVisualCluster(span, ref i, ref col);
        endChar = i; var slice = span[startChar..endChar];
        return slice.IsEmpty ? "" : slice.IndexOf('\t') >= 0 ? slice.ToString().Replace('\t', ' ')
            : (startChar == 0 && endChar == span.Length ? line : slice.ToString());
    }
    public static int CharOffsetToVisualCol(string? line, int charOffset) =>
        string.IsNullOrEmpty(line) || charOffset <= 0 ? 0 : Math.Min(charOffset, line.Length) is var lim &&
        IsAsciiPrint(line.AsSpan()) ? lim : StepVisual(line.AsSpan(), lim, long.MaxValue).Col;
    public static int VisualColToCharOffset(string? line, int targetCol) =>
        string.IsNullOrEmpty(line) || targetCol <= 0 ? 0 : IsAsciiPrint(line.AsSpan())
            ? Math.Min(targetCol, line.Length) : StepVisual(line.AsSpan(), line.Length, targetCol).Idx;
    public static int PrevClusterStart(string? line, int charOffset) =>
        string.IsNullOrEmpty(line) || charOffset <= 0 ? 0 : Math.Min(charOffset, line.Length) is var lim &&
        IsAsciiPrint(line.AsSpan()) ? Math.Max(0, lim - 1) : StepVisual(line.AsSpan(), lim, long.MaxValue).Prev;
    public static int NextClusterEnd(string? line, int charOffset) {
        if (string.IsNullOrEmpty(line) || charOffset >= line.Length) return line?.Length ?? 0;
        var s = line.AsSpan(); var i = Math.Max(0, charOffset);
        if (IsAsciiPrint(s)) return Math.Min(s.Length, i + 1);
        var col = 0; AdvanceVisualCluster(s, ref i, ref col); return i;
    }
    private static bool TryMaybeBase64Decode(string raw, out string decoded) {
        return (raw.IndexOfAny(['{', '}', ':', '"', '\'']) < 0 && ShareLinkParser.TryDecodeCompactBase64(raw, 12, out var cand, true)
            && cand.Length > 0 && cand.Count(static c => (!char.IsControl(c) || c is '\r' or '\n' or '\t') && c != '\uFFFD') >= cand.Length * 0.85)
            ? (decoded = cand) != null : (decoded = "") == null;
    }
}
