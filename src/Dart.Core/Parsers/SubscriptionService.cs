using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Dart.Core.Converter;
using Dart.Core.Models;

namespace Dart.Core.Parsers;

public sealed class ParsedSubscriptionResult
{
    public string Format { get; init; } = "unknown";
    public List<ProxyNode> Nodes { get; init; } = [];
    public List<PolicyGroup> PolicyGroups { get; init; } = [];
    public List<string> ClashRules { get; init; } = [];
    public Dictionary<string, RuleProviderDef> ClashRuleProviders { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, System.Text.Json.JsonElement>> ClashProxyProviders { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<string>> ClashHosts { get; init; } = new(StringComparer.Ordinal);
    public ProfileDnsConfig? ClashDns { get; init; }
}

public sealed class FetchedSubscriptionResult
{
    public string Raw { get; init; } = "";
    public ParsedSubscriptionResult Parsed { get; init; } = new();
    public SubscriptionUserInfo? UserInfo { get; init; }
}

public static partial class SubscriptionService
{
    public const int MaxSubscriptionBytes = 32 * 1024 * 1024;

    private static readonly HttpClient DirectClient = new(CreateHttpHandler(proxyPort: 0))
    {
        Timeout = TimeSpan.FromSeconds(25),
        MaxResponseContentBufferSize = MaxSubscriptionBytes
    };

    private static readonly string[] SubscriptionUserAgents =
        ["mihomo/1.18.10", "clash-verge/v2.0.2", "ClashforWindows/0.20.39", "clash.meta", "Clash/2023.08.17"];

    [GeneratedRegex(@"^\s*(?:proxies|proxy-providers)\s*:", RegexOptions.Multiline)]
    private static partial Regex FastClashRegex();

    private static SocketsHttpHandler CreateHttpHandler(int proxyPort)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            UseProxy = proxyPort > 0
        };
        if (proxyPort > 0) handler.Proxy = new WebProxy($"http://127.0.0.1:{proxyPort}");
        else handler.PooledConnectionLifetime = TimeSpan.FromMinutes(2);
        return handler;
    }

    private static Uri ParseHttpUri(string url, string label) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : throw new ArgumentException($"{label} must begin with http:// or https://.");

    public static void DeduplicateNodeNames(IList<ProxyNode> nodes)
    {
        var used = new HashSet<string>(nodes.Count, StringComparer.Ordinal);
        var nextSuffix = new Dictionary<string, int>(nodes.Count, StringComparer.Ordinal);
        for (var i = 0; i < nodes.Count; i++)
        {
            var baseName = string.IsNullOrWhiteSpace(nodes[i].Name)
                ? $"{(string.IsNullOrWhiteSpace(nodes[i].Type) ? "node" : nodes[i].Type)} {i + 1}"
                : nodes[i].Name.Trim();
            nodes[i].Name = CoreConfigBuilder.AllocateUniqueNodeName(baseName, used, nextSuffix);
        }
    }

    public static async Task<ParsedSubscriptionResult> ParseContentAsync(string rawText, CancellationToken ct = default)
    {
        var text = rawText ?? "";
        return text.Length >= 65_536 || Encoding.UTF8.GetByteCount(text) >= 128 * 1024
            ? await Task.Run(() => ParseContent(text), ct).ConfigureAwait(false)
            : ParseContent(text);
    }

    public static ParsedSubscriptionResult ParseContent(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return new ParsedSubscriptionResult { Format = "empty" };

        var hasDecoded = TryMaybeBase64Decode(rawText, out var decoded);
        string[] candidates = hasDecoded ? [rawText, decoded] : [rawText];
        var parsedFast = new bool[candidates.Length];

        for (var i = 0; i < candidates.Length; i++)
        {
            if (!FastClashRegex().IsMatch(candidates[i])) continue;
            parsedFast[i] = true;
            var clash = ClashYamlParser.Parse(candidates[i]);
            if (clash.IsClash && (clash.Nodes.Count > 0 || clash.ProxyProviders.Count > 0)) return ToClashResult(clash);
        }

        // Reuse already-decoded base64 payload directly to avoid decoding multi-MB base64 twice.
        var linkNodes = ShareLinkParser.ParseSubscriptionLinks(hasDecoded ? decoded : rawText, alreadyDecoded: hasDecoded);
        if (linkNodes.Count > 0)
        {
            DeduplicateNodeNames(linkNodes);
            return new ParsedSubscriptionResult { Format = "links", Nodes = linkNodes };
        }

        for (var i = 0; i < candidates.Length; i++)
        {
            if (parsedFast[i]) continue;
            var clash = ClashYamlParser.Parse(candidates[i]);
            if (clash.Nodes.Count > 0 || clash.ProxyProviders.Count > 0) return ToClashResult(clash);
        }
        return new ParsedSubscriptionResult { Format = "unknown" };
    }

    private static ParsedSubscriptionResult ToClashResult(ParsedClashDocument clash) => new()
    {
        Format = "clash",
        Nodes = clash.Nodes,
        PolicyGroups = clash.PolicyGroups,
        ClashRules = clash.Rules,
        ClashRuleProviders = clash.RuleProviders,
        ClashProxyProviders = clash.ProxyProviders,
        ClashHosts = clash.Hosts,
        ClashDns = clash.Dns
    };

    public static async Task<FetchedSubscriptionResult> FetchSubscriptionAsync(string url, int proxyPort, CancellationToken ct = default)
    {
        var uri = ParseHttpUri(url, "Subscription URL");
        FetchedSubscriptionResult? usableLinksFallback = null;
        Exception? lastError = null;
        var effectiveProxyPort = proxyPort;

        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        overallCts.CancelAfter(TimeSpan.FromSeconds(45));

        foreach (var ua in SubscriptionUserAgents)
        {
            if (overallCts.IsCancellationRequested)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                lastError ??= new TimeoutException("Timed out fetching subscription.");
                break;
            }
            try
            {
                var (body, userInfo, statusCode, usedDirectFallback) = await FetchUrlWithProxyFallbackAsync(uri, ua, effectiveProxyPort, overallCts.Token).ConfigureAwait(false);
                if (usedDirectFallback) effectiveProxyPort = 0;

                if (statusCode is 400 or 401 or 403 or 406)
                {
                    lastError = new HttpRequestException($"Subscription server returned HTTP {statusCode}.");
                    continue;
                }
                if (statusCode is < 200 or >= 300) throw new HttpRequestException($"Subscription server returned HTTP {statusCode}.");

                var parsed = await ParseContentAsync(body, ct).ConfigureAwait(false);
                var current = new FetchedSubscriptionResult { Raw = body, Parsed = parsed, UserInfo = userInfo };
                if (parsed.Format == "clash" && (parsed.Nodes.Count > 0 || parsed.ClashProxyProviders.Count > 0)) return current;
                if (parsed.Format == "links" && parsed.Nodes.Count > 0) usableLinksFallback ??= current;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { lastError = new TimeoutException("Timed out fetching subscription."); break; }
            catch (Exception ex) { lastError = ex; break; }
        }

        return usableLinksFallback ?? throw (lastError ?? new InvalidDataException("Subscription response did not contain any valid Clash config or proxy links."));
    }

    public static async Task<List<string>> FetchRemoteRuleSetAsync(string url, string target, int proxyPort, CancellationToken ct = default)
    {
        var uri = ParseHttpUri(url, "Remote rule URL");
        var (body, _, status, _) = await FetchUrlWithProxyFallbackAsync(uri, "clash-verge/v2.0.2", proxyPort, ct).ConfigureAwait(false);
        if (status is < 200 or >= 300) throw new HttpRequestException($"Rule-set server returned HTTP {status}.");

        var rules = LocalRulesEngine.RuleListToClashRules(body, target);
        return rules.Count > 0 ? rules : throw new InvalidDataException("Remote rule-set response did not contain any valid rules.");
    }

    public static SubscriptionUserInfo? ParseSubscriptionUserInfo(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue)) return null;
        long? upload = null, download = null, total = null, expire = null;

        foreach (var part in headerValue.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (!double.TryParse(part[(eq + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var num) || !double.IsFinite(num) || num < 0)
                continue;
            var floored = Math.Floor(num);
            var val = floored >= 9223372036854775808.0 ? long.MaxValue : (long)floored;
            switch (part[..eq].Trim().ToLowerInvariant())
            {
                case "upload": upload = val; break;
                case "download": download = val; break;
                case "total": total = val; break;
                case "expire": expire = val; break;
            }
        }
        return upload == null && download == null && total == null && expire == null
            ? null
            : new SubscriptionUserInfo { Upload = upload, Download = download, Total = total, Expire = expire };
    }

    private static async Task<(string Body, SubscriptionUserInfo? UserInfo, int StatusCode, bool UsedDirectFallback)> FetchUrlWithProxyFallbackAsync(
        Uri uri, string userAgent, int proxyPort, CancellationToken ct)
    {
        if (proxyPort > 0)
        {
            try
            {
                var proxied = await ExecuteGetAsync(uri, userAgent, proxyPort, ct).ConfigureAwait(false);
                // Proxy node failure often surfaces as HTTP 502/503/504/407; retry direct before failing.
                if (proxied.StatusCode is not (502 or 503 or 504 or 407))
                    return (proxied.Body, proxied.UserInfo, proxied.StatusCode, false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }

            var directAfterProxy = await ExecuteGetAsync(uri, userAgent, 0, ct).ConfigureAwait(false);
            return (directAfterProxy.Body, directAfterProxy.UserInfo, directAfterProxy.StatusCode, true);
        }
        var direct = await ExecuteGetAsync(uri, userAgent, 0, ct).ConfigureAwait(false);
        return (direct.Body, direct.UserInfo, direct.StatusCode, false);
    }

    internal static Task<(string Body, SubscriptionUserInfo? UserInfo, int StatusCode)> ExecuteGetForTestAsync(
        Uri uri, string userAgent, int proxyPort, int bodyReadTimeoutMs, CancellationToken ct) =>
        ExecuteGetAsync(uri, userAgent, proxyPort, ct, bodyReadTimeoutMs);

    private static async Task<(string Body, SubscriptionUserInfo? UserInfo, int StatusCode)> ExecuteGetAsync(
        Uri uri, string userAgent, int proxyPort, CancellationToken ct, int? bodyReadTimeoutMs = null)
    {
        using var ownedClient = proxyPort > 0
            ? new HttpClient(CreateHttpHandler(proxyPort), disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(25),
                MaxResponseContentBufferSize = MaxSubscriptionBytes
            }
            : null;
        var client = ownedClient ?? DirectClient;
        var readTimeout = TimeSpan.FromMilliseconds(bodyReadTimeoutMs ?? 15_000);
        var totalTimeout = TimeSpan.FromMilliseconds(bodyReadTimeoutMs.HasValue ? Math.Max(bodyReadTimeoutMs.Value * 2, 1000) : 25_000);

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        req.Headers.TryAddWithoutValidation("Accept", "*/*");

        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        totalCts.CancelAfter(totalTimeout);

        try
        {
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, totalCts.Token).ConfigureAwait(false);
            SubscriptionUserInfo? userInfo = resp.Headers.TryGetValues("subscription-userinfo", out var values)
                ? ParseSubscriptionUserInfo(values.FirstOrDefault())
                : null;

            await using var stream = await resp.Content.ReadAsStreamAsync(totalCts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buffer = ArrayPool<byte>.Shared.Rent(32768);
            try
            {
                while (true)
                {
                    using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(totalCts.Token);
                    chunkCts.CancelAfter(readTimeout);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, 32768), chunkCts.Token).ConfigureAwait(false);
                    if (read <= 0) break;
                    if (ms.Length + read > MaxSubscriptionBytes) throw new InvalidDataException("Response exceeds 32 MB limit.");
                    ms.Write(buffer, 0, read);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }

            return (Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), userInfo, (int)resp.StatusCode);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out reading response from {uri.Host}.");
        }
    }

    private static bool TryMaybeBase64Decode(string raw, out string decoded)
    {
        if (raw.IndexOfAny(['{', '}', ':', '"', '\'']) < 0 &&
            ShareLinkParser.TryDecodeCompactBase64(raw, minLength: 12, out var candidate, strictPadding: true) &&
            candidate.Length > 0 &&
            candidate.Count(static c => c is >= ' ' and <= '~' or '\r' or '\n' or '\t') >= candidate.Length * 0.7)
        {
            decoded = candidate;
            return true;
        }
        decoded = "";
        return false;
    }
}
