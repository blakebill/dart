using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using Ccb = Dart.Core.Converter.CoreConfigBuilder;
using SC = System.StringComparer;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Runtime.Rt;

namespace Dart.Core.Parsers;

public sealed class ParsedSubscriptionResult {
    public string Format { get; init; } = "unknown"; public List<ProxyNode> Nodes { get; init; } = [];
    public List<PolicyGroup> PolicyGroups { get; init; } = []; public List<string> ClashRules { get; init; } = [];
    public Dictionary<string, RuleProviderDef> ClashRuleProviders { get; init; } = new(SC.Ordinal);
    public Dictionary<string, Dictionary<string, JsonElement>> ClashProxyProviders { get; init; } = new(SC.Ordinal);
    public Dictionary<string, List<string>> ClashHosts { get; init; } = new(SC.Ordinal);
    public ProfileDnsConfig? ClashDns { get; init; } }

public sealed class FetchedSubscriptionResult { public string Raw { get; init; } = "";
    public ParsedSubscriptionResult Parsed { get; init; } = new(); public SubscriptionUserInfo? UserInfo { get; init; } }

public static class SubscriptionService {
    public const int MaxSubscriptionBytes = 32 * 1024 * 1024;
    private const StringComparison Ord = StringComparison.Ordinal;
    private static readonly HttpClient DirectClient = new(CreateHttpHandler(0)) {
        Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = MaxSubscriptionBytes };
    // External subscription panels require Clash Meta/Verge UAs for VLESS Reality/Hy2/TUIC/AnyTLS; browser UA is fallback.
    private static readonly string[] SubscriptionUserAgents = [
        "clash-verge/v2.2.3", "mihomo/1.19.10", "ClashMetaForAndroid/2.11.5.Meta", "clash.meta",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36" ];

    private static SocketsHttpHandler CreateHttpHandler(int proxyPort) => new() {
        AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = true, MaxAutomaticRedirections = 5,
        ConnectTimeout = TimeSpan.FromSeconds(15), UseProxy = proxyPort > 0,
        Proxy = proxyPort > 0 ? new WebProxy($"http://127.0.0.1:{proxyPort}") : null,
        PooledConnectionLifetime = proxyPort > 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(2) };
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
            nodes[i].Name = CoreConfigBuilder.AllocateUniqueNodeName(n, used, next);
        }
    }
    public static async Task<ParsedSubscriptionResult> ParseContentAsync(string rawText, CancellationToken ct = default) =>
        (rawText ?? "") is var t && (t.Length >= 65_536 || Encoding.UTF8.GetByteCount(t) >= 128 * 1024)
            ? await Task.Run(() => ParseContent(t), ct).ConfigureAwait(false) : ParseContent(t);

    public static ParsedSubscriptionResult ParseContent(string rawText) {
        if (string.IsNullOrWhiteSpace(rawText)) return new() { Format = "empty" };
        rawText = rawText.TrimStart('\uFEFF'); var hasDec = TryMaybeBase64Decode(rawText, out var dec);
        string[] cands = hasDec ? [rawText, dec] : [rawText]; var fast = new bool[cands.Length];
        static ParsedSubscriptionResult ToClash(ParsedClashDocument c) => new() {
            Format = "clash", Nodes = c.Nodes, PolicyGroups = c.PolicyGroups, ClashRules = c.Rules, ClashHosts = c.Hosts,
            ClashRuleProviders = c.RuleProviders, ClashProxyProviders = c.ProxyProviders, ClashDns = c.Dns };
        for (var i = 0; i < cands.Length; i++)
            if (HasFastClashKey(cands[i]) && (fast[i] = true) && ClashYamlParser.Parse(cands[i]) is { IsClash: true } cl &&
                (cl.Nodes.Count > 0 || cl.ProxyProviders.Count > 0)) return ToClash(cl);
        var links = ShareLinkParser.ParseSubscriptionLinks(hasDec ? dec : rawText, alreadyDecoded: hasDec);
        if (links.Count > 0) { DeduplicateNodeNames(links); return new() { Format = "links", Nodes = links }; }
        for (var i = 0; i < cands.Length; i++)
            if (!fast[i] && ClashYamlParser.Parse(cands[i]) is var c && (c.Nodes.Count > 0 || c.ProxyProviders.Count > 0))
                return ToClash(c);
        return new() { Format = "unknown" };
    }

    public static async Task<FetchedSubscriptionResult> FetchSubscriptionAsync(
        string url, int proxyPort, CancellationToken ct = default, int fallbackProxyPort = 0) {
        var uri = ParseHttpUri(url, "Subscription URL");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromSeconds(45));
        int? altPort = proxyPort > 0 ? 0 : (fallbackProxyPort > 0 ? fallbackProxyPort : null);
        var (clash, links, err, tryAlt) = await TryFetchOnRouteAsync(uri, proxyPort, cts.Token, ct).ConfigureAwait(false);
        if (clash != null) return clash;
        if (links == null && tryAlt && altPort.HasValue && !cts.IsCancellationRequested) {
            var (ac, al, ae, _) = await TryFetchOnRouteAsync(uri, altPort.Value, cts.Token, ct).ConfigureAwait(false);
            if (ac != null) return ac; links ??= al; err = ae ?? err;
        }
        return links ?? throw (err ?? new InvalidDataException(
            "Subscription response did not contain any valid Clash config or proxy links."));
    }
    private static async Task<(FetchedSubscriptionResult? Clash, FetchedSubscriptionResult? Links, Exception? Error, bool TryAlt)>
        TryFetchOnRouteAsync(Uri uri, int routePort, CancellationToken overallCt, CancellationToken userCt) {
        FetchedSubscriptionResult? linksFb = null; Exception? lastErr = null; bool tryAlt = false; int linksHits = 0;
        foreach (var ua in SubscriptionUserAgents) {
            if (linksFb != null && ua.StartsWith("Mozilla/5.0", Ord)) break;
            if (overallCt.IsCancellationRequested)
                { userCt.ThrowIfCancellationRequested(); lastErr ??= new TimeoutException("Timed out fetching subscription."); break; }
            try {
                var (body, ui, status) = await ExecuteGetAsync(uri, ua, routePort, overallCt).ConfigureAwait(false);
                if (status is < 200 or >= 300) {
                    lastErr = new HttpRequestException($"Subscription server returned HTTP {status}.");
                    if (status is 400 or 401 or 403 or 406) { tryAlt = true; continue; }
                    if (status is >= 500 or 407) tryAlt = true; break;
                }
                var parsed = await ParseContentAsync(body, userCt).ConfigureAwait(false);
                var cur = new FetchedSubscriptionResult { Raw = body, Parsed = parsed, UserInfo = ui };
                if (parsed.Format == "clash" && (parsed.Nodes.Count > 0 || parsed.ClashProxyProviders.Count > 0))
                    return (cur, linksFb, null, false);
                if (parsed.Format == "links" && parsed.Nodes.Count > 0) { linksFb ??= cur; if (++linksHits >= 2) break; }
                else tryAlt = true;
            } catch (OperationCanceledException) when (userCt.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { lastErr = new TimeoutException("Timed out fetching subscription."); tryAlt = true; break; }
            catch (Exception ex) { lastErr = ex; tryAlt = true; break; }
        }
        return (null, linksFb, lastErr, tryAlt);
    }

    public static async Task<List<string>> FetchRemoteRuleSetAsync(
        string url, string target, int proxyPort, CancellationToken ct = default) {
        var uri = ParseHttpUri(url, "Remote rule URL"); const string ua = "clash-verge/v2.0.2";
        (string Body, SubscriptionUserInfo? UserInfo, int StatusCode) resp = default; var ok = false;
        if (proxyPort > 0) try {
            var p = await ExecuteGetAsync(uri, ua, proxyPort, ct).ConfigureAwait(false);
            if (p.StatusCode is not (>= 500 or 407)) { resp = p; ok = true; }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch { }
        if (!ok) resp = await ExecuteGetAsync(uri, ua, 0, ct).ConfigureAwait(false);
        if (resp.StatusCode is < 200 or >= 300) throw new HttpRequestException($"Rule-set server returned HTTP {resp.StatusCode}.");
        return LocalRulesEngine.RuleListToClashRules(resp.Body ?? "", target) is { Count: > 0 } rules
            ? rules : throw new InvalidDataException("Remote rule-set response did not contain any valid rules.");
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
                case "upload": upload = val; break; case "download": download = val; break;
                case "total": total = val; break; case "expire": expire = val; break; }
        }
        return upload == null && download == null && total == null && expire == null
            ? null : new() { Upload = upload, Download = download, Total = total, Expire = expire };
    }
    internal static Task<(string Body, SubscriptionUserInfo? UserInfo, int StatusCode)> ExecuteGetForTestAsync(
        Uri uri, string userAgent, int proxyPort, int bodyReadTimeoutMs, CancellationToken ct) =>
        ExecuteGetAsync(uri, userAgent, proxyPort, ct, bodyReadTimeoutMs);
    private static async Task<(string Body, SubscriptionUserInfo? UserInfo, int StatusCode)> ExecuteGetAsync(
        Uri uri, string userAgent, int proxyPort, CancellationToken ct, int? bodyReadTimeoutMs = null) {
        using var owned = proxyPort > 0 ? new HttpClient(CreateHttpHandler(proxyPort), true)
            { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = MaxSubscriptionBytes } : null;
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
            return (Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), ui, (int)resp.StatusCode);
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new TimeoutException($"Timed out reading response from {uri.Host}."); }
    }

    public static string NormalizeEditorLineEndings(string? raw) =>
        string.IsNullOrEmpty(raw) ? "" : !raw.Contains('\r') ? raw : raw.Replace("\r\n", "\n").Replace('\r', '\n');
    private static bool IsAsciiPrint(ReadOnlySpan<char> s) => s.IndexOfAnyExceptInRange('\u0020', '\u007E') < 0;
    private static bool IsRegInd(ReadOnlySpan<char> s, int i) =>
        i + 1 < s.Length && s[i] == '\uD83C' && s[i + 1] is >= '\uDDE6' and <= '\uDDFF';
    private static bool IsComb(char c) =>
        c >= 0x0300 && CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark;
    private static void AdvanceVisualCluster(ReadOnlySpan<char> s, ref int i, ref int col) {
        var c = s[i];
        if (c <= 0x7F) {
            col++; var keycap = false;
            while (++i < s.Length) if (s[i] == '\u20E3') keycap = true;
                else if (s[i] is not ('\uFE0E' or '\uFE0F') && !IsComb(s[i])) break;
            if (keycap) col++; return;
        }
        i += IsRegInd(s, i) ? (IsRegInd(s, i + 2) ? 4 : 2)
            : (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) ? 2 : 1);
        col += 2;
        while (i < s.Length)
            if (s[i] is '\uFE0E' or '\uFE0F' or '\u20E3' || IsComb(s[i])) i++;
            else if (i + 1 < s.Length && ((s[i] == '\uD83C' && s[i + 1] is >= '\uDFFB' and <= '\uDFFF') ||
                                          (s[i] == '\uDB40' && s[i + 1] is >= '\uDC20' and <= '\uDC7F'))) i += 2;
            else if (s[i] == '\u200D' && i + 1 < s.Length)
                { i++; i += i + 1 < s.Length && char.IsHighSurrogate(s[i]) && char.IsLowSurrogate(s[i + 1]) ? 2 : 1; }
            else break;
    }
    private static (int Idx, int Prev, int Col) StepVisual(ReadOnlySpan<char> s, int maxIdx, long maxCol) {
        int i = 0, prev = 0, col = 0;
        while (i < maxIdx && col < maxCol) { prev = i; AdvanceVisualCluster(s, ref i, ref col); } return (i, prev, col);
    }
    public static int MeasureVisualCols(string? line) => CharOffsetToVisualCol(line, int.MaxValue);
    public static string SliceVisualCols(string? line, int startCol, int maxCols) =>
        SliceVisualCols(line, startCol, maxCols, out _, out _);
    public static string SliceVisualCols(string? line, int startCol, int maxCols, out int startChar, out int endChar) {
        if (string.IsNullOrEmpty(line) || maxCols <= 0 || (startCol > 0 && 2L * line.Length <= startCol))
            { startChar = endChar = line?.Length ?? 0; return ""; }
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

public sealed class SubscriptionNodeServiceHooks {
    public Func<bool> IsEnglish { get; init; } = static () => true;
    public Func<int> GetRunningProxyPort { get; init; } = static () => 0;
    public Func<bool> HasCoreBinary { get; init; } = static () => false;
    public Func<bool>? IsCoreProcessRunning { get; init; }
    public Func<string?> GetEffectiveActiveProfileId { get; init; } = static () => null;
    public Func<bool, CancellationToken, bool, Task> CommitMutationAsync { get; init; } = static (_, _, _) => Task.CompletedTask;
    public Func<CancellationToken, Task> StartCoreAsync { get; init; } = static _ => Task.CompletedTask;
    public Func<CancellationToken, Task> RestartCoreIfRunningAsync { get; init; } = static _ => Task.CompletedTask;
    public Func<bool, CancellationToken, Task> StopCoreAsync { get; init; } = static (_, _) => Task.CompletedTask;
    public Func<HydratedSubscription?, AppSettings?, bool, CancellationToken, Task> BuildValidatedCandidateConfigAsync { get; init; }
        = static (_, _, _, _) => Task.CompletedTask;
    public Func<HydratedSubscription?, AppSettings?, bool, bool, CancellationToken, Task<PreparedKernelApply>>? BuildPreparedApplyAsync { get; init; }
    public Func<HydratedSubscription?, AppSettings, bool, Exception, string?, Action?, Task> CompensateActiveKernelUnlockedAsync { get; init; }
        = static (_, _, _, _, _, _) => Task.CompletedTask;
    public Func<ConfigApplyTicket, bool, CancellationToken, Task<bool>>? ConfirmAppliedTicketAsync { get; init; }
    public Action? MarkSavedPendingStartIfStopped { get; init; }
    public Action? RaiseStateChanged { get; init; }
    public Action<bool>? TrimIfDeepSleep { get; init; }
    public Action<string>? Log { get; init; }
    public Func<string, string?, long>? BeginTxLog { get; init; }
    public Action<long, string, OperationResultStatus, long, string?>? EndTxLog { get; init; }
    public Func<string, int, CancellationToken, int, Task<FetchedSubscriptionResult>>? FetchSubscriptionAsync { get; init; }
}

public sealed class SubscriptionNodeService(
    AppStore store, ProfileHistoryStore history, TransactionJournal transactions,
    RecoveryCoordinator recovery, RuntimeService runtime, ConfigApplyTracker applyTracker,
    SubscriptionNodeServiceHooks? hooks = null) {
    private readonly AppStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly ProfileHistoryStore _history = history ?? throw new ArgumentNullException(nameof(history));
    private readonly TransactionJournal _transactions = transactions ?? throw new ArgumentNullException(nameof(transactions));
    private readonly RecoveryCoordinator _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
    private readonly RuntimeService _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    private readonly ConfigApplyTracker _applyTracker = applyTracker ?? throw new ArgumentNullException(nameof(applyTracker));
    private readonly SubscriptionNodeServiceHooks _hooks = hooks ?? new();
    private readonly Lock _subRefreshGate = new();
    private readonly Dictionary<string, List<CancellationTokenSource>> _subRefreshTokens = new(ScOrd);

    private bool IsEn => _hooks.IsEnglish();
    private string Msg(string en, string zh) => IsEn ? en : zh;
    private AppSettings Cfg => _store.GetSettings();
    private int RunningProxyPort => _hooks.GetRunningProxyPort();
    private bool HasCoreBinary => _hooks.HasCoreBinary();
    private bool IsCoreProcessRunning => _hooks.IsCoreProcessRunning?.Invoke() ?? _runtime.IsCoreRunning;
    private void Log(string msg) => _hooks.Log?.Invoke(msg);
    private void MarkSavedPendingStartIfStopped() => _hooks.MarkSavedPendingStartIfStopped?.Invoke();
    private void RaiseStateChanged() => _hooks.RaiseStateChanged?.Invoke();
    private void TrimIfDeepSleep(bool compact) => _hooks.TrimIfDeepSleep?.Invoke(compact);
    private long BeginTxLog(string op, string? resourceId = null) => _hooks.BeginTxLog?.Invoke(op, resourceId) ?? 0;
    private void EndTxLog(long txId, string op, OperationResultStatus status, long elapsedMs, string? detail = null) =>
        _hooks.EndTxLog?.Invoke(txId, op, status, elapsedMs, detail);

    private ProfileVersionConflictException NewVersionConflict(string id) => new(id, Msg(
        "Profile was updated in the background since you opened the editor. Click Save again to overwrite with your draft.",
        "打开编辑器后配置已在后台更新。再次点击「保存」将以当前草稿覆盖，或关闭放弃。"));
    private Task<bool> ConfirmAppliedTicketAsync(ConfigApplyTicket ticket, bool completePendingRecovery, CancellationToken ct) =>
        _hooks.ConfirmAppliedTicketAsync is { } fn ? fn(ticket, completePendingRecovery, ct)
            : Task.FromResult(_applyTracker.TryConfirmApplied(
                ticket, _runtime.CurrentCoreGeneration, ticket.InputSnapshot, IsEn, out _, out _));

    public static string GenerateRandomProfileName(IReadOnlyCollection<string>? existingNames = null) {
        const string alpha = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        static string Gen(int len) => string.Create(len, alpha, static (sp, a) => {
            for (var i = 0; i < sp.Length; i++) sp[i] = a[RandomNumberGenerator.GetInt32(a.Length)];
        });
        for (var i = 0; i < 32; i++)
            if (Gen(i < 24 ? 4 : 6) is var c && (existingNames == null || !existingNames.Contains(c, ScIc))) return c;
        return Gen(6);
    }
    private static HydratedSubscription ApplyParsed(HydratedSubscription t, ParsedSubscriptionResult p, string raw, long now) {
        (t.Format, t.UpdatedAt, t.Nodes, t.PolicyGroups) = (p.Format, now, p.Nodes, p.PolicyGroups);
        (t.ClashRules, t.ClashRuleProviders, t.ClashProxyProviders) = (p.ClashRules, p.ClashRuleProviders, p.ClashProxyProviders);
        (t.ClashHosts, t.ClashDns, t.Raw) = (p.ClashHosts, p.ClashDns, raw); return t;
    }
    private static void RequireNodesOrProviders(ParsedSubscriptionResult p, string msg)
        { if (p.Nodes.Count == 0 && p.ClashProxyProviders.Count == 0) throw new InvalidDataException(msg); }

    private void ClearDeadSelection(string? a, string? b = null) {
        if (_store.SelectedNode is { Length: > 0 } s && (Eq(s, a) || Eq(s, b))) _store.SelectedNode = AutoGroup;
        if (_store.GetNodeOverride()?.Name is { Length: > 0 } o && (Eq(o, a) || Eq(o, b))) _store.SetNodeOverride(null);
    }
    public async Task<CustomNodeRecord> SaveCustomNodeAsync(CustomNodeRecord record, CancellationToken ct = default) {
        var oldName = HasText(record.Id) ? _store.GetCustomNode(record.Id)?.Node.Name : null;
        var saved = _store.SaveCustomNode(record); if (!saved.Enabled) ClearDeadSelection(oldName, saved.Node.Name);
        else if (!string.IsNullOrEmpty(oldName) && !Eq(oldName, saved.Node.Name) && Eq(_store.SelectedNode, oldName))
            _store.SelectedNode = saved.Node.Name;
        await CA(_hooks.CommitMutationAsync(true, ct, true)); return saved;
    }
    public async Task<List<CustomNodeRecord>> ImportCustomNodesAsync(
        string rawText, string defaultHostPortProto = "socks5", string? dialerProxy = null, CancellationToken ct = default) {
        var parsed = ShareLinkParser.ParseCustomNodeBatchInput(rawText, defaultHostPortProto);
        if (parsed.Count == 0) throw new InvalidDataException(
            Msg("No valid share links or proxy endpoints found.", "未能识别有效的节点分享链接或代理地址。"));
        if (!Blank(dialerProxy)) foreach (var n in parsed) if (Blank(n.DialerProxy)) n.DialerProxy = dialerProxy.Trim();
        var saved = _store.SaveCustomNodesBatch(parsed);
        await CA(_hooks.CommitMutationAsync(true, ct, false)); return saved;
    }
    public async Task<bool> RemoveCustomNodeAsync(string id, CancellationToken ct = default) {
        var ex = _store.GetCustomNode(id); if (!_store.RemoveCustomNode(id)) return false;
        if (ex != null) ClearDeadSelection(ex.Node.Name);
        await CA(_hooks.CommitMutationAsync(true, ct, true)); return true;
    }

    private CancellationTokenSource RegisterSubscriptionRefresh(string id, CancellationToken ct) {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelNow = false;
        lock (_subRefreshGate) {
            if (_runtime.ShuttingDown) cancelNow = true;
            else {
                if (!_subRefreshTokens.TryGetValue(id, out var list)) _subRefreshTokens[id] = list = [];
                list.Add(cts);
            }
        }
        if (cancelNow) Try(cts.Cancel);
        return cts;
    }
    private void UnregisterSubscriptionRefresh(string id, CancellationTokenSource cts) {
        lock (_subRefreshGate)
            if (_subRefreshTokens.TryGetValue(id, out var list) && list.Remove(cts) && list.Count == 0)
                _subRefreshTokens.Remove(id);
    }
    public void CancelSubscriptionRefreshes(string? id = null) {
        List<CancellationTokenSource>? toCancel = null;
        lock (_subRefreshGate) {
            if (id != null) {
                if (_subRefreshTokens.Remove(id, out var list)) toCancel = list;
            } else if (_subRefreshTokens.Count > 0) {
                toCancel = [];
                foreach (var list in _subRefreshTokens.Values) toCancel.AddRange(list);
                _subRefreshTokens.Clear();
            }
        }
        if (toCancel != null) foreach (var cts in toCancel) Try(cts.Cancel);
    }

    public async Task<HydratedSubscription> AddSubscriptionAsync(
        string? customName, string inputUrlOrText, CancellationToken ct = default) {
        var trimmed = (inputUrlOrText ?? "").Trim();
        if (trimmed.Length == 0) throw new ArgumentException("Please provide a subscription URL or share links.");
        var names = _store.ListSubscriptions().Select(static s => s.Name).ToHashSet(ScIc);
        var name = Blank(customName) ? GenerateRandomProfileName(names) : customName.Trim();
        ParsedSubscriptionResult parsed; string raw, url = ""; SubscriptionUserInfo? userInfo = null;
        if (!trimmed.Contains('\n') && !trimmed.Contains('\r')
            && (trimmed.StartsWith("http://", IC) || trimmed.StartsWith("https://", IC))) {
            var fetch = _hooks.FetchSubscriptionAsync ?? SubscriptionService.FetchSubscriptionAsync;
            var f = await CA(fetch(trimmed, RunningProxyPort, ct, 0));
            RequireNodesOrProviders(f.Parsed, "Subscription response did not contain any valid nodes or proxy-providers.");
            (parsed, raw, url, userInfo) = (f.Parsed, f.Raw, trimmed, f.UserInfo);
        } else {
            parsed = await CA(SubscriptionService.ParseContentAsync(trimmed, ct));
            RequireNodesOrProviders(parsed, "Could not parse any valid Clash nodes or share links."); raw = trimmed;
        }
        var sub = new HydratedSubscription { Id = Guid.NewGuid().ToString(), Name = name, Url = url, UserInfo = userInfo };
        var saved = _store.SaveSubscription(ApplyParsed(sub, parsed, raw, NowMs()), true);
        MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return saved;
    }
    public Task UpdateSubscriptionMetadataAsync(
        string id, string name, string url, int autoUpdateMinutes, bool updateViaProxy, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        if (Blank(id)) throw new KeyNotFoundException("Subscription not found.");
        var txId = BeginTxLog("UpdateSubscriptionMetadata", id); var sw = Stopwatch.StartNew();
        var trimmedUrl = (url ?? "").Trim();
        var urlChanged = false;
        var found = _store.TryUpdateSubscriptionMetadata(id, e => {
            urlChanged = !Eq((e.Url ?? "").Trim(), trimmedUrl);
            e.Name = Blank(name) ? "Profile" : name.Trim();
            e.Url = trimmedUrl;
            e.AutoUpdateMinutes = autoUpdateMinutes;
            e.UpdateViaProxy = updateViaProxy;
        });
        if (!found) {
            EndTxLog(txId, "UpdateSubscriptionMetadata", OperationResultStatus.FailedWithoutChange, sw.ElapsedMilliseconds, "not found");
            throw new KeyNotFoundException("Subscription not found.");
        }
        if (urlChanged) CancelSubscriptionRefreshes(id);
        MarkSavedPendingStartIfStopped();
        RaiseStateChanged();
        EndTxLog(txId, "UpdateSubscriptionMetadata", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
        return Task.CompletedTask;
    }
    private async Task ApplySubMutationOrRollbackAsync(
        string id, long expectedObjectGeneration, long expectedCommittedContentRevision,
        HydratedSubscription rollback, bool wasRun, CancellationToken ct) {
        if (!wasRun) {
            if (_store.GetSubscriptionMetadata(id) is { } m && m.ObjectGeneration == expectedObjectGeneration
                && m.ContentRevision == expectedCommittedContentRevision)
                _history.Save(rollback);
            MarkSavedPendingStartIfStopped();
            RaiseStateChanged(); return;
        }
        try {
            await CA(_hooks.RestartCoreIfRunningAsync(ct));
            if (_store.GetSubscriptionMetadata(id) is { } m && m.ObjectGeneration == expectedObjectGeneration)
                _history.Save(rollback);
        } catch (OperationSupersededException) {
            if (_store.GetSubscriptionMetadata(id) is { } m && m.ObjectGeneration == expectedObjectGeneration)
                _history.Save(rollback);
            throw;
        } catch (OperationCanceledException) when (_runtime.ShuttingDown) { throw; }
        catch (Exception primaryEx) {
            var rolledBack = _store.TryRollbackSubscriptionContent(
                id, expectedObjectGeneration, expectedCommittedContentRevision, rollback, out _);
            if (!rolledBack) { RaiseStateChanged(); throw; }
            Exception? recEx = null;
            if (!_runtime.ShuttingDown && (_runtime.CoreIntended || IsCoreProcessRunning)) {
                using var recCts = CreateRecoveryCts(15_000);
                try {
                    if (!IsCoreProcessRunning) await CA(_hooks.StartCoreAsync(recCts.Token));
                    else if (!Eq(_applyTracker.AppliedProfileId, id) || Blank(_applyTracker.AppliedConfigHash)
                        || !Eq(_applyTracker.AppliedConfigHash, rollback.ConfigHash))
                        await CA(_hooks.RestartCoreIfRunningAsync(recCts.Token));
                } catch (Exception ex) { recEx = ex; }
            }
            if (recEx != null) {
                _runtime.RuntimeState = CoreRuntimeState.Faulted;
                var errMsg = Msg(
                    $"Failed to restore core after rolling back profile change: {recEx.Message}",
                    $"回滚配置变更后恢复内核运行失败：{recEx.Message}");
                _applyTracker.SetState(RuntimeConsistencyState.RecoveryRequired, errMsg);
                RaiseStateChanged();
                throw new OperationRecoveryException(
                    errMsg, OperationResultStatus.FailedWithRecoveryRequired, primaryEx, recEx);
            }
            _applyTracker.MarkRolledBack(Msg("Profile change failed to apply and was rolled back.", "配置变更应用失败，已自动回滚。"));
            RaiseStateChanged(); throw;
        }
    }
    public async Task<bool> RemoveSubscriptionAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) return false;
        var wasActive = Eq(_store.ActiveSubId, id);
        var removed = _store.RemoveSubscription(id);
        CancelSubscriptionRefreshes(id);
        _history.Remove(id);
        if (!removed) return false;
        if (wasActive && _runtime.ActiveOrIntended) {
            if (_hooks.GetEffectiveActiveProfileId() != null) await CA(_hooks.RestartCoreIfRunningAsync(ct));
            else await CA(_hooks.StopCoreAsync(true, ct));
        } else { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); }
        return true;
    }
    public async Task<ProfileUpdateSummary> RefreshSubscriptionAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) throw new KeyNotFoundException("Subscription not found.");
        var txId = BeginTxLog("RefreshSubscription", id); var sw = Stopwatch.StartNew();
        using var linkedCts = RegisterSubscriptionRefresh(id, ct);
        var rct = linkedCts.Token;
        try {
            if (!_store.TryBeginSubscriptionRefresh(id, NowMs(), out var ticket))
                throw new KeyNotFoundException("Subscription not found.");
            if (Blank(ticket.Url))
                throw new InvalidOperationException("Local profiles do not have a remote URL to update.");
            var port = RunningProxyPort;
            var fetch = _hooks.FetchSubscriptionAsync ?? SubscriptionService.FetchSubscriptionAsync;
            var fetched = await CA(fetch(
                ticket.Url, ticket.UpdateViaProxy ? port : 0, rct, ticket.UpdateViaProxy ? 0 : port));
            RequireNodesOrProviders(fetched.Parsed,
                "Subscription update returned 0 nodes and 0 proxy-providers; kept existing configuration.");
            if (!_store.TryCommitSubscriptionRefresh(in ticket, fetched.Parsed, fetched.Raw, fetched.UserInfo,
                NowMs(), out var status, out var prev, out var saved)) {
                throw status switch {
                    RefreshCommitStatus.Deleted or RefreshCommitStatus.Replaced =>
                        new KeyNotFoundException("Subscription was deleted or replaced during update."),
                    RefreshCommitStatus.SourceChanged or RefreshCommitStatus.ContentSuperseded =>
                        new OperationSupersededException("subscription-refresh", rct),
                    _ => new InvalidOperationException($"Subscription refresh commit failed ({status}).")
                };
            }
            var summary = Fingerprints.ComputeUpdateSummary(prev!, saved!);
            var wasRun = Eq(_store.ActiveSubId, id) && _runtime.ActiveOrIntended;
            try {
                await CA(ApplySubMutationOrRollbackAsync(
                    id, saved!.ObjectGeneration, saved.ContentRevision, prev!, wasRun, rct));
            } finally { TrimIfDeepSleep(true); }
            EndTxLog(txId, "RefreshSubscription", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
            return summary;
        } catch (OperationSupersededException ex) {
            EndTxLog(txId, "RefreshSubscription", OperationResultStatus.Superseded, sw.ElapsedMilliseconds, ex.Message);
            throw;
        } catch (OperationCanceledException ex) {
            EndTxLog(txId, "RefreshSubscription", OperationResultStatus.Cancelled, sw.ElapsedMilliseconds, ex.Message);
            throw;
        } catch (Exception ex) {
            EndTxLog(txId, "RefreshSubscription",
                ex is OperationRecoveryException ore ? ore.Status : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        } finally { UnregisterSubscriptionRefresh(id, linkedCts); }
    }
    public async Task<HydratedSubscription> SaveRawSubscriptionContentAsync(
        string id, string rawContent, CancellationToken ct = default,
        string? expectedConfigHash = null, bool applyToRuntime = true) {
        var txId = BeginTxLog("SaveRawSubscription", id); var sw = Stopwatch.StartNew();
        try {
            var norm = SubscriptionService.NormalizeEditorLineEndings(rawContent);
            var parsed = await CA(Task.Run(() => SubscriptionService.ParseContent(norm), ct));
            RequireNodesOrProviders(parsed, "Edited content contains no supported nodes or proxy-providers.");
            var meta = _store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
            if (expectedConfigHash != null && !Eq(meta.ConfigHash, expectedConfigHash))
                throw NewVersionConflict(id);
            HydratedSubscription BuildCandidate(SubscriptionMetadata m) {
                var c = new HydratedSubscription();
                m.CopyMetadataTo(c);
                ApplyParsed(c, parsed, norm, NowMs());
                c.ClashProxyProviders = ProxyProviderValidator.NormalizeProxyProviders(c.ClashProxyProviders);
                c.ConfigHash = Fingerprints.ConfigFingerprint(c);
                return c;
            }
            if (Eq(_store.ActiveSubId, id) && _runtime.ActiveOrIntended && applyToRuntime) {
                var savedLive = await CA(_runtime.RunLifecycleAsync(async opCt => {
                    var liveMeta = _store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
                    if (expectedConfigHash != null && !Eq(liveMeta.ConfigHash, expectedConfigHash))
                        throw NewVersionConflict(id);
                    var cand = BuildCandidate(liveMeta);
                    if (!Eq(_store.ActiveSubId, id) || !_runtime.ActiveOrIntended) {
                        if (Eq(_store.ActiveSubId, id))
                            await CA(_hooks.BuildValidatedCandidateConfigAsync(cand, Cfg, HasCoreBinary, opCt));
                        if (!_store.TryRestoreSubscriptionContent(id, cand, out var p0, out var s0, replaceUserInfo: false))
                            throw new KeyNotFoundException("Subscription not found.");
                        if (p0 != null) Try(() => _history.Save(p0));
                        MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return s0!;
                    }
                    var s = Cfg;
                    var buildPrepared = _hooks.BuildPreparedApplyAsync
                        ?? throw new InvalidOperationException("BuildPreparedApplyAsync hook is not configured.");
                    var prepCand = await CA(buildPrepared(cand, s, HasCoreBinary, true, opCt));
                    var wasSys = _runtime.HasSystemProxy;
                    var reqSeq = _applyTracker.NextRequestSeq();
                    var jRec = _transactions.Begin("SaveRawSubscription", id, liveMeta.ConfigHash, cand.ConfigHash,
                        "ApplyingExternal", previousRevision: liveMeta.ConfigHash, targetRevision: cand.ConfigHash,
                        requiresActiveProfile: true);
                    using var txScope = _recovery.TrackInFlight(jRec.TransactionId);
                    try {
                        ConfigApplyTicket appliedTicket;
                        try {
                            await CA(_runtime.CancelAuxLanesAsync());
                            appliedTicket = await CA(_runtime.ReloadOrRestartCandidateUnlockedAsync(
                                prepCand, opCt, null, closeConns: false, reqSeq: reqSeq, confirmApplied: false));
                        } catch (Exception applyEx) {
                            if (!_runtime.ShuttingDown) {
                                Try(() => _transactions.UpdatePhase(jRec.TransactionId, "RollingBack"));
                                await CA(_hooks.CompensateActiveKernelUnlockedAsync(
                                    null, Cfg, wasSys, applyEx, jRec.TransactionId, txScope.Dispose));
                            } else Try(() => _transactions.Complete(jRec.TransactionId));
                            throw;
                        }
                        try {
                            if (expectedConfigHash != null && _store.GetSubscriptionMetadata(id) is { } curM
                                && !Eq(curM.ConfigHash, expectedConfigHash))
                                throw NewVersionConflict(id);
                            if (!_store.TryRestoreSubscriptionContent(id, cand, out var prev, out var saved, replaceUserInfo: false))
                                throw new KeyNotFoundException("Subscription not found.");
                            Try(() => _transactions.Complete(jRec.TransactionId));
                            txScope.Dispose();
                            _recovery.CompleteSupersededForExplicitOperation("SaveRawSubscription", id, jRec.TransactionId,
                                $"Superseded by verified raw save of '{id}'.", Log);
                            appliedTicket = appliedTicket with {
                                InputSnapshot = appliedTicket.InputSnapshot with { ProfileContentRevision = saved!.ContentRevision }
                            };
                            await CA(ConfirmAppliedTicketAsync(appliedTicket, true, opCt));
                            if (prev != null) Try(() => _history.Save(prev));
                            RaiseStateChanged();
                            return saved!;
                        } catch (Exception commitEx) {
                            if (!_runtime.ShuttingDown) {
                                Try(() => _transactions.UpdatePhase(jRec.TransactionId, "RollingBack"));
                                await CA(_hooks.CompensateActiveKernelUnlockedAsync(
                                    null, Cfg, wasSys, commitEx, jRec.TransactionId, txScope.Dispose));
                            } else Try(() => _transactions.Complete(jRec.TransactionId));
                            throw;
                        }
                    } finally { txScope.Dispose(); }
                }, ct));
                EndTxLog(txId, "SaveRawSubscription", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
                return savedLive;
            }
            var next = BuildCandidate(meta);
            if (Eq(_store.ActiveSubId, id))
                await CA(_hooks.BuildValidatedCandidateConfigAsync(next, Cfg, HasCoreBinary, ct));
            if (expectedConfigHash != null && _store.GetSubscriptionMetadata(id) is { } checkMeta
                && !Eq(checkMeta.ConfigHash, expectedConfigHash))
                throw NewVersionConflict(id);
            if (!_store.TryRestoreSubscriptionContent(id, next, out var prevStopped, out var savedStopped, replaceUserInfo: false))
                throw new KeyNotFoundException("Subscription not found.");
            if (prevStopped != null) Try(() => _history.Save(prevStopped));
            if (!_runtime.ActiveOrIntended) MarkSavedPendingStartIfStopped();
            RaiseStateChanged();
            EndTxLog(txId, "SaveRawSubscription", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
            return savedStopped!;
        } catch (Exception ex) {
            EndTxLog(txId, "SaveRawSubscription",
                ex is OperationRecoveryException ore ? ore.Status
                    : ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        }
    }
    public async Task RollbackSubscriptionAsync(string id, CancellationToken ct = default) {
        var txId = BeginTxLog("RollbackSubscription", id); var sw = Stopwatch.StartNew();
        try {
            var prev = _history.Load(id) ?? throw new InvalidOperationException("No previous version is available.");
            var meta = _store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
            if (Eq(_store.ActiveSubId, id)) {
                var cand = prev.Clone(true);
                meta.CopyMetadataTo(cand);
                cand.Format = prev.Format; cand.Nodes = prev.Nodes; cand.PolicyGroups = prev.PolicyGroups;
                cand.ClashRules = prev.ClashRules; cand.ClashRuleProviders = prev.ClashRuleProviders;
                cand.ClashProxyProviders = prev.ClashProxyProviders; cand.ClashHosts = prev.ClashHosts;
                cand.ClashDns = prev.ClashDns; cand.Raw = prev.Raw;
                await CA(_hooks.BuildValidatedCandidateConfigAsync(cand, Cfg, HasCoreBinary, ct));
            }
            if (!_store.TryRestoreSubscriptionContent(id, prev, out var cur, out var saved))
                throw new KeyNotFoundException("Subscription not found.");
            var wasRun = Eq(_store.ActiveSubId, id) && _runtime.ActiveOrIntended;
            await CA(ApplySubMutationOrRollbackAsync(id, saved!.ObjectGeneration, saved.ContentRevision, cur!, wasRun, ct));
            EndTxLog(txId, "RollbackSubscription", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
        } catch (Exception ex) {
            EndTxLog(txId, "RollbackSubscription",
                ex is OperationRecoveryException ore ? ore.Status
                    : ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        }
    }
}

public sealed class ProfileActivationServiceHooks {
    public Func<bool> IsEnglish { get; init; } = static () => true;
    public Func<ConfigInputSnapshot>? CaptureCurrentDesiredSnapshot { get; init; }
    public Func<HydratedSubscription, AppSettings, string?, IReadOnlyList<LocalRuleRecord>,
        IReadOnlyList<HydratedCustomRuleSet>, BuiltCoreConfig>? BuildConfigCore { get; init; }
    public Func<ConfigApplyTicket, bool, CancellationToken, Task<bool>>? ConfirmAppliedTicketAsync { get; init; }
    public Action? MarkSavedPendingStartIfStopped { get; init; }
    public Action? RefreshRecoverySummarySnapshot { get; init; }
    public Action? RaiseStateChanged { get; init; }
    public Action<string>? Log { get; init; }
    public Func<string, string?, long>? BeginTxLog { get; init; }
    public Action<long, string, OperationResultStatus, long, string?>? EndTxLog { get; init; }
}

public sealed class ProfileActivationService(
    AppStore store, CoreManager core, TransactionJournal transactions,
    RecoveryCoordinator recovery, RuntimeService runtime, ConfigApplyTracker applyTracker,
    ProfileActivationServiceHooks? hooks = null) {
    public const string CustomOnlyProfileId = "__custom__";
    private readonly AppStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly CoreManager _core = core ?? throw new ArgumentNullException(nameof(core));
    private readonly TransactionJournal _transactions = transactions ?? throw new ArgumentNullException(nameof(transactions));
    private readonly RecoveryCoordinator _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
    private readonly RuntimeService _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    private readonly ConfigApplyTracker _applyTracker = applyTracker ?? throw new ArgumentNullException(nameof(applyTracker));
    private readonly ProfileActivationServiceHooks _hooks = hooks ?? new();

    private bool IsEn => _hooks.IsEnglish();
    private string Msg(string en, string zh) => IsEn ? en : zh;
    private AppSettings Cfg => _store.GetSettings();
    private void Log(string msg) => _hooks.Log?.Invoke(msg);
    private void MarkSavedPendingStartIfStopped() => _hooks.MarkSavedPendingStartIfStopped?.Invoke();
    private void RefreshRecoverySummarySnapshot() => _hooks.RefreshRecoverySummarySnapshot?.Invoke();
    private void RaiseStateChanged() => _hooks.RaiseStateChanged?.Invoke();
    private long BeginTxLog(string op, string? resourceId = null) => _hooks.BeginTxLog?.Invoke(op, resourceId) ?? 0;
    private void EndTxLog(long txId, string op, OperationResultStatus status, long elapsedMs, string? detail = null) =>
        _hooks.EndTxLog?.Invoke(txId, op, status, elapsedMs, detail);

    public string? GetEffectiveActiveProfileId() =>
        _store.ActiveSubId ?? (_store.HasEnabledCustomNodes() ? CustomOnlyProfileId : null);

    public HydratedSubscription? BuildEffectiveProfile(
        HydratedSubscription? baseSub, IReadOnlyList<CustomNodeRecord> enabledCustom) {
        if (enabledCustom.Count == 0) return baseSub;
        var cap = enabledCustom.Count + (baseSub?.Nodes.Count ?? 0);
        HashSet<string> used = new(cap, ScOrd); Dictionary<string, int> nextSfx = new(ScOrd);
        List<ProxyNode>? subNodes = null;
        if (baseSub != null) {
            subNodes = new List<ProxyNode>(baseSub.Nodes.Count);
            foreach (var n in baseSub.Nodes) {
                if (n == null) continue; var bn = Blank(n.Name) ? "node" : n.Name;
                if (used.Contains(bn) || Ccb.ReservedNodeNamesIgnoreCase.Contains(bn)) {
                    var ren = n.Clone(); ren.Name = Ccb.AllocateUniqueNodeName(bn, used, nextSfx); subNodes.Add(ren);
                } else { used.Add(bn); nextSfx.TryAdd(bn, 2); subNodes.Add(n); }
            }
        }
        var customNodes = new List<ProxyNode>(enabledCustom.Count);
        foreach (var rec in enabledCustom) {
            var cn = rec.Node.Clone(); cn.CustomNodeId = rec.Id; var fb = $"{cn.Type.ToUpperInvariant()} {cn.Server}:{cn.Port}";
            cn.Name = Ccb.AllocateUniqueNodeName(Blank(cn.Name) ? fb : cn.Name, used, nextSfx); customNodes.Add(cn);
        }
        if (baseSub == null) return new() {
            Id = CustomOnlyProfileId, Name = Msg("Custom Nodes", "自定义节点"), Format = "custom",
            UpdatedAt = enabledCustom.Max(static c => c.UpdatedAt), Nodes = customNodes
        };
        List<ProxyNode> nodes = [.. customNodes, .. subNodes!];
        var merged = new HydratedSubscription {
            Nodes = nodes, PolicyGroups = baseSub.PolicyGroups, ClashRules = baseSub.ClashRules,
            ClashRuleProviders = baseSub.ClashRuleProviders, ClashProxyProviders = baseSub.ClashProxyProviders,
            ClashHosts = baseSub.ClashHosts, ClashDns = baseSub.ClashDns, Raw = baseSub.Raw
        }; baseSub.CopyMetadataTo(merged); return merged;
    }

    public HydratedSubscription? GetEffectiveActiveProfile() =>
        BuildEffectiveProfile(_store.GetSubscription(_store.ActiveSubId), _store.ListCustomNodes().Where(static c => c.Enabled).ToList());

    public BuiltCoreConfig BuildConfigCore(
        HydratedSubscription prof, AppSettings s, string? selectedNode,
        IReadOnlyList<LocalRuleRecord> localRules, IReadOnlyList<HydratedCustomRuleSet> enabledRuleSets) {
        if (_hooks.BuildConfigCore is { } customBuilder)
            return customBuilder(prof, s, selectedNode, localRules, enabledRuleSets);
        var hasGeo = _core.EnsureAndCheckGeoData();
        if (s.BlockQuic && !hasGeo) Log("BlockQuic skipped because GeoData (fletch.fgd) is missing.");
        var extra = new List<string>(LocalRulesEngine.BuildRuleLines(localRules));
        foreach (var crs in enabledRuleSets) if (crs.Enabled && crs.Rules.Count > 0) extra.AddRange(crs.Rules);
        var built = Ccb.Build(prof, new() {
            Settings = s, Selected = selectedNode, ClashApiSecret = _core.ClashApiSecret,
            KernelSmart = true, KernelSmartMode = true, HasGeoData = hasGeo, ExtraRules = extra
        });
        if (built.IncompatibleNodes > 0) Log($"Fletch compatibility filter skipped {built.IncompatibleNodes} unsupported node(s) "
            + $"({Ccb.FormatCompatibilityReasonSummary(built.IncompatibleReasons, true)}).");
        return built;
    }

    public Task<(HydratedSubscription Profile, BuiltCoreConfig Built)> BuildCurrentConfigInternalAsync() {
        var prof = GetEffectiveActiveProfile() ?? throw new InvalidOperationException(Msg(
            "Please import a subscription profile or add a custom node first.", "请先导入订阅配置或添加自定义节点。"));
        return Task.FromResult((prof, BuildConfigCore(
            prof, Cfg, _store.SelectedNode, _store.ListLocalRules(), _store.GetAllHydratedCustomRuleSets(true))));
    }

    private (long CustomNodesVersion, List<CustomNodeRecord> EnabledCustom) CaptureEnabledCustomNodesSnapshot() {
        for (var i = 0; i < 3; i++) {
            var v1 = _store.CustomNodesVersion;
            var enabled = _store.ListCustomNodes().Where(static c => c.Enabled).ToList();
            if (_store.CustomNodesVersion == v1) return (v1, enabled);
        }
        return (_store.CustomNodesVersion, _store.ListCustomNodes().Where(static c => c.Enabled).ToList());
    }
    private (long LocalRulesRevision, List<LocalRuleRecord> LocalRules) CaptureLocalRulesSnapshot() {
        for (var i = 0; i < 3; i++) {
            var r1 = _store.LocalRulesRevision;
            var rules = _store.ListLocalRules();
            if (_store.LocalRulesRevision == r1) return (r1, rules);
        }
        return (_store.LocalRulesRevision, _store.ListLocalRules());
    }
    private ConfigInputSnapshot CaptureCurrentDesiredSnapshot() {
        if (_hooks.CaptureCurrentDesiredSnapshot is { } fn) return fn();
        var activeId = _store.ActiveSubId;
        var meta = HasText(activeId) ? _store.GetSubscriptionMetadata(activeId) : null;
        var customVer = _store.CustomNodesVersion;
        var effId = meta?.Id ?? (_store.HasEnabledCustomNodes() ? CustomOnlyProfileId : null);
        List<EnabledRuleSetStamp> stamps = [];
        foreach (var c in _store.ListCustomRuleSets())
            if (c.Enabled) stamps.Add(new(c.Id, c.ObjectGeneration, c.ContentRevision, c.Target));
        return ConfigInputSnapshot.Create(
            effId, meta?.ConfigHash, meta?.ObjectGeneration ?? 0, meta?.ContentRevision ?? 0,
            meta?.FallbackNodes, customVer, _store.LocalRulesRevision, stamps,
            Cfg, _store.SelectedNode, _store.GetNodeOverride());
    }
    private Task<bool> ConfirmAppliedTicketAsync(ConfigApplyTicket ticket, bool completePendingRecovery, CancellationToken ct) =>
        _hooks.ConfirmAppliedTicketAsync is { } fn ? fn(ticket, completePendingRecovery, ct)
            : Task.FromResult(_applyTracker.TryConfirmApplied(
                ticket, _runtime.CurrentCoreGeneration, CaptureCurrentDesiredSnapshot(), IsEn, out _, out _));

    public async Task<(HydratedSubscription Prof, BuiltCoreConfig Built, ConfigInputSnapshot InputSnapshot)>
        BuildPreparedCandidateConfigAsync(
            HydratedSubscription? candidateActiveSub, AppSettings? candidateSettings = null,
            string? candidateSelectedNode = null, ManagedNodeOverride? candidatePinOverride = null,
            bool useExplicitPin = false, bool validateWithCore = false, bool isPreCommitCandidate = false,
            CancellationToken ct = default) {
        var (customNodesVer, enabledCustom) = CaptureEnabledCustomNodesSnapshot();
        var prof = BuildEffectiveProfile(candidateActiveSub, enabledCustom)
            ?? throw new InvalidOperationException(Msg(
                "Please import a subscription profile or add a custom node first.", "请先导入订阅配置或添加自定义节点。"));
        ct.ThrowIfCancellationRequested();
        var miss = ProxyProviderValidator.FindUnavailableProviderFiles(prof.ClashProxyProviders, _core.CoreDataDirectory);
        if (miss.Count > 0)
            throw new FileNotFoundException($"Profile references missing local proxy-provider file(s): {string.Join(", ", miss)}");
        var s = (candidateSettings ?? Cfg).Clone();
        var sel = candidateSelectedNode ?? _store.SelectedNode ?? AutoGroup;
        var pin = useExplicitPin ? candidatePinOverride?.Clone() : _store.GetNodeOverride();
        var (localRulesRev, localRules) = CaptureLocalRulesSnapshot();
        var hydratedRuleSets = _store.GetAllHydratedCustomRuleSets(true);
        List<EnabledRuleSetStamp> enabledCrsStamps = [];
        foreach (var crs in hydratedRuleSets)
            if (crs.Enabled) enabledCrsStamps.Add(new(crs.Id, crs.ObjectGeneration, crs.ContentRevision, crs.Target));
        var built = BuildConfigCore(prof, s, sel, localRules, hydratedRuleSets);
        var rawSnap = ConfigInputSnapshot.Create(
            prof.Id, prof.ConfigHash, prof.ObjectGeneration, prof.ContentRevision,
            prof.FallbackNodes, customNodesVer, localRulesRev, enabledCrsStamps, s, sel, pin);
        var currentDesired = CaptureCurrentDesiredSnapshot();
        ConfigInputSnapshot inputSnap;
        if (isPreCommitCandidate) {
            var (_, baseVer) = _applyTracker.SyncDesired(currentDesired);
            inputSnap = rawSnap with { SourceDesiredVersion = baseVer };
        } else if (Eq(rawSnap.Fingerprint, currentDesired.Fingerprint)) {
            (inputSnap, _) = _applyTracker.SyncDesired(rawSnap);
        } else {
            var (_, latestVer) = _applyTracker.SyncDesired(currentDesired);
            inputSnap = rawSnap with { SourceDesiredVersion = latestVer > 1 ? latestVer - 1 : 0 };
        }
        ct.ThrowIfCancellationRequested();
        if (validateWithCore && _core.ResolveBinaryPath() != null) {
            var (ok, output) = await CA(_core.ValidateConfigYamlAsync(built.Yaml, ct));
            if (!ok) throw new InvalidDataException(HasText(output)
                ? $"Core configuration validation failed: {output}"
                : "Core configuration validation failed.");
        }
        return (prof, built, inputSnap);
    }

    public async Task<(HydratedSubscription Prof, BuiltCoreConfig Built)> BuildValidatedCandidateConfigAsync(
        HydratedSubscription? candidateActiveSub, AppSettings? candidateSettings = null,
        string? candidateSelectedNode = null, bool validateWithCore = false, CancellationToken ct = default) {
        var (prof, built, _) = await CA(BuildPreparedCandidateConfigAsync(
            candidateActiveSub, candidateSettings, candidateSelectedNode,
            validateWithCore: validateWithCore, isPreCommitCandidate: true, ct: ct));
        return (prof, built);
    }

    public async Task<PreparedKernelApply> BuildPreparedApplyAsync(
        HydratedSubscription? candidateActiveSub, AppSettings? candidateSettings = null,
        string? candidateSelectedNode = null, ManagedNodeOverride? candidatePinOverride = null,
        bool useExplicitPin = false, bool validateWithCore = false, bool isPreCommitCandidate = false,
        CancellationToken ct = default) {
        var (prof, built, snap) = await CA(BuildPreparedCandidateConfigAsync(
            candidateActiveSub, candidateSettings, candidateSelectedNode, candidatePinOverride,
            useExplicitPin, validateWithCore, isPreCommitCandidate, ct));
        return new(prof, snap.SettingsSnapshot, built, snap, candidatePinOverride, useExplicitPin);
    }

    public Task<PreparedKernelApply> BuildPreparedConfigAsync(CancellationToken ct = default) =>
        BuildPreparedApplyAsync(_store.GetSubscription(_store.ActiveSubId), ct: ct);

    public async Task CompensateActiveKernelUnlockedAsync(
        HydratedSubscription? fallbackSub, AppSettings s, bool wasSys, Exception primaryEx, string? jTxId,
        ManagedNodeOverride? pinOverride = null, bool useExplicitPin = false, Action? releaseInFlight = null) {
        Exception? recEx = null;
        using var recCts = CreateRecoveryCts(15_000);
        try {
            var targetSub = fallbackSub ?? (_store.ActiveSubId != null ? _store.GetSubscription(_store.ActiveSubId) : null);
            var enabledCustom = _store.ListCustomNodes().Where(static c => c.Enabled).ToList();
            if (BuildEffectiveProfile(targetSub, enabledCustom) == null) {
                if (_runtime.IsCoreRunning) await CA(_runtime.StopUnlockedAsync(true));
                _applyTracker.MarkRolledBack(Msg("Change failed; core stopped because no active profile remains.",
                    "变更失败，因当前无有效配置已停止内核。"));
                if (jTxId != null) Try(() => _transactions.Complete(jTxId));
                releaseInFlight?.Invoke(); RefreshRecoverySummarySnapshot();
                RaiseStateChanged();
                return;
            }
            var prepPrev = await CA(BuildPreparedApplyAsync(
                targetSub, s, candidatePinOverride: pinOverride, useExplicitPin: useExplicitPin,
                validateWithCore: false, ct: recCts.Token));
            await CA(_runtime.ReloadOrRestartCandidateUnlockedAsync(
                prepPrev, recCts.Token, wasSys, closeConns: true, allowHotReloadWithPreserve: true,
                completePendingRecovery: false));
            _applyTracker.MarkRolledBack(Msg("Change failed and was rolled back to the previous configuration.",
                "变更应用失败，已回滚至原配置。"));
            if (jTxId != null) Try(() => _transactions.Complete(jTxId));
            releaseInFlight?.Invoke(); RefreshRecoverySummarySnapshot();
        } catch (Exception ex) { recEx = ex; }
        if (recEx != null) {
            if (jTxId != null) Try(() => _transactions.MarkRecoveryRequired(jTxId, recEx.Message));
            _runtime.RuntimeState = CoreRuntimeState.Faulted;
            var errMsg = Msg(
                $"Change failed and restoring the previous configuration also failed: {recEx.Message}",
                $"变更失败，且恢复原配置时也失败：{recEx.Message}");
            _applyTracker.SetState(
                jTxId != null ? RuntimeConsistencyState.Unknown : RuntimeConsistencyState.RecoveryRequired, errMsg);
            releaseInFlight?.Invoke(); RefreshRecoverySummarySnapshot();
            RaiseStateChanged();
            throw new OperationRecoveryException(
                errMsg, OperationResultStatus.FailedWithRecoveryRequired, primaryEx, recEx);
        }
        RaiseStateChanged();
    }

    public async Task ActivateSubscriptionAsync(string id, CancellationToken ct = default) {
        _ = _store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
        await CA(_runtime.RunLifecycleAsync(async opCt => {
            var txId = BeginTxLog("ActivateProfile", id); var sw = Stopwatch.StartNew();
            _ = _store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
            var (prevId, prevPin, wasRun, wasSys) = (
                _store.ActiveSubId, _store.GetNodeOverride(), _runtime.ActiveOrIntended, _runtime.HasSystemProxy);
            if (Eq(prevId, id)) {
                EndTxLog(txId, "ActivateProfile", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
                return;
            }
            if (!wasRun) {
                _store.CommitProfileActivation(id);
                await CA(_runtime.CancelAuxLanesAsync());
                MarkSavedPendingStartIfStopped();
                RaiseStateChanged();
                EndTxLog(txId, "ActivateProfile", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
                return;
            }
            PreparedKernelApply prepB;
            var pinForB = prevPin != null && HasText(prevPin.ProfileId) && Eq(prevPin.ProfileId, id) ? prevPin : null;
            try {
                var subB = _store.GetSubscription(id) ?? throw new KeyNotFoundException("Subscription not found.");
                prepB = await CA(BuildPreparedApplyAsync(
                    subB, Cfg, candidatePinOverride: pinForB, useExplicitPin: true,
                    validateWithCore: _core.ResolveBinaryPath() != null, isPreCommitCandidate: true, ct: opCt));
            } catch (Exception ex) {
                EndTxLog(txId, "ActivateProfile",
                    ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                    sw.ElapsedMilliseconds, ex.Message);
                throw;
            }
            var prevHash = prevId != null ? _store.GetSubscriptionMetadata(prevId)?.ConfigHash : null;
            var reqSeq = _applyTracker.NextRequestSeq();
            var jRec = _transactions.Begin("ActivateProfile", id, prevId, id, "ApplyingExternal",
                previousRevision: prevHash, targetRevision: prepB.Profile.ConfigHash, requiresActiveProfile: true);
            using var txScope = _recovery.TrackInFlight(jRec.TransactionId);
            var storeCommitted = false;
            try {
                await CA(_runtime.CancelAuxLanesAsync());
                var appliedTicket = await CA(_runtime.ReloadOrRestartCandidateUnlockedAsync(
                    prepB, opCt, null, closeConns: true, reqSeq: reqSeq, confirmApplied: false));
                opCt.ThrowIfCancellationRequested();
                _store.CommitProfileActivation(id);
                storeCommitted = true;
                Try(() => _transactions.Complete(jRec.TransactionId));
                txScope.Dispose();
                _recovery.CompleteSupersededForExplicitOperation("ActivateProfile", id, jRec.TransactionId,
                    $"Superseded by verified activation of '{id}'.", Log);
                await CA(ConfirmAppliedTicketAsync(appliedTicket, completePendingRecovery: true, opCt));
                RaiseStateChanged();
                EndTxLog(txId, "ActivateProfile", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
            } catch (Exception primaryEx) {
                if (_runtime.ShuttingDown) { Try(() => _transactions.Complete(jRec.TransactionId)); throw; }
                Try(() => _transactions.UpdatePhase(jRec.TransactionId, "RollingBack"));
                if (storeCommitted) {
                    Try(() => {
                        if (prevId == null || _store.GetSubscriptionMetadata(prevId) != null)
                            _store.CommitProfileActivation(prevId, clearIncompatibleOverride: false);
                        _store.SetNodeOverride(prevPin);
                    });
                }
                var curA = prevId != null ? _store.GetSubscription(prevId) : null;
                try {
                    await CA(CompensateActiveKernelUnlockedAsync(
                        curA, Cfg, wasSys, primaryEx, jRec.TransactionId, pinOverride: prevPin, useExplicitPin: true,
                        releaseInFlight: txScope.Dispose));
                } catch (OperationRecoveryException ore) {
                    EndTxLog(txId, "ActivateProfile", ore.Status, sw.ElapsedMilliseconds, ore.Message);
                    throw;
                }
                EndTxLog(txId, "ActivateProfile",
                    primaryEx is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedAndRolledBack,
                    sw.ElapsedMilliseconds, primaryEx.Message);
                throw;
            } finally { txScope.Dispose(); }
        }, ct));
    }
}
