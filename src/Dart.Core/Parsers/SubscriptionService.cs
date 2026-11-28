using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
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

    private static readonly HttpClient DirectClient = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        UseProxy = false
    })
    {
        Timeout = TimeSpan.FromSeconds(25),
        MaxResponseContentBufferSize = MaxSubscriptionBytes
    };

    private static readonly string[] SubscriptionUserAgents =
    [
        "mihomo/1.18.10",
        "clash-verge/v2.0.2",
        "ClashforWindows/0.20.39",
        "clash.meta",
        "Clash/2023.08.17"
    ];

    [GeneratedRegex(@"^\s*(?:proxies|proxy-providers)\s*:", RegexOptions.Multiline)]
    private static partial Regex FastClashRegex();

    [GeneratedRegex(@"^[A-Za-z0-9+/_-]+={0,2}$")]
    private static partial Regex CompactBase64Regex();

    public static void DeduplicateNodeNames(IList<ProxyNode> nodes)
    {
        var reservedIgnoreCase = AppConstants.ReservedNodeNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var nextSuffix = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var i = 0; i < nodes.Count; i++)
        {
            var baseName = string.IsNullOrWhiteSpace(nodes[i].Name)
                ? $"{(string.IsNullOrWhiteSpace(nodes[i].Type) ? "node" : nodes[i].Type)} {i + 1}"
                : nodes[i].Name.Trim();

            var candidate = baseName;
            if (reservedIgnoreCase.Contains(candidate) || used.Contains(candidate))
            {
                var suffix = nextSuffix.GetValueOrDefault(baseName, 2);
                while (reservedIgnoreCase.Contains($"{baseName} {suffix}") || used.Contains($"{baseName} {suffix}"))
                    suffix++;
                candidate = $"{baseName} {suffix}";
                nextSuffix[baseName] = suffix + 1;
            }
            else
            {
                nextSuffix[baseName] = 2;
            }

            used.Add(candidate);
            nodes[i].Name = candidate;
        }
    }

    public static async Task<ParsedSubscriptionResult> ParseContentAsync(string rawText, CancellationToken ct = default)
    {
        if (Encoding.UTF8.GetByteCount(rawText ?? "") >= 128 * 1024)
            return await Task.Run(() => ParseContent(rawText ?? ""), ct).ConfigureAwait(false);
        return ParseContent(rawText ?? "");
    }

    public static ParsedSubscriptionResult ParseContent(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return new ParsedSubscriptionResult { Format = "empty" };

        var candidates = new List<string> { rawText };
        if (TryMaybeBase64Decode(rawText, out var decoded))
            candidates.Add(decoded);

        foreach (var candidate in candidates)
        {
            if (!FastClashRegex().IsMatch(candidate)) continue;
            var clash = ClashYamlParser.Parse(candidate);
            if (clash.IsClash && (clash.Nodes.Count > 0 || clash.ProxyProviders.Count > 0))
            {
                return new ParsedSubscriptionResult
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
            }
        }

        var linkNodes = ShareLinkParser.ParseSubscriptionLinks(rawText);
        if (linkNodes.Count > 0)
        {
            DeduplicateNodeNames(linkNodes);
            return new ParsedSubscriptionResult
            {
                Format = "links",
                Nodes = linkNodes
            };
        }

        foreach (var candidate in candidates)
        {
            var clash = ClashYamlParser.Parse(candidate);
            if (clash.Nodes.Count > 0 || clash.ProxyProviders.Count > 0)
            {
                return new ParsedSubscriptionResult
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
            }
        }

        return new ParsedSubscriptionResult { Format = "unknown" };
    }

    public static async Task<FetchedSubscriptionResult> FetchSubscriptionAsync(
        string url,
        int proxyPort,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Subscription URL must begin with http:// or https://.");
        }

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
                if (usedDirectFallback)
                    effectiveProxyPort = 0;

                if (statusCode is 400 or 401 or 403 or 406)
                {
                    lastError = new HttpRequestException($"Subscription server returned HTTP {statusCode}.");
                    continue;
                }
                if (statusCode < 200 || statusCode >= 300)
                    throw new HttpRequestException($"Subscription server returned HTTP {statusCode}.");

                var parsed = await ParseContentAsync(body, ct).ConfigureAwait(false);
                var current = new FetchedSubscriptionResult
                {
                    Raw = body,
                    Parsed = parsed,
                    UserInfo = userInfo
                };

                if (parsed.Format == "clash" && (parsed.Nodes.Count > 0 || parsed.ClashProxyProviders.Count > 0))
                    return current;
                if (parsed.Format == "links" && parsed.Nodes.Count > 0)
                {
                    usableLinksFallback ??= current;
                    continue;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                lastError = new TimeoutException("Timed out fetching subscription.");
                break;
            }
            catch (Exception ex)
            {
                lastError = ex;
                break;
            }
        }

        if (usableLinksFallback != null)
            return usableLinksFallback;

        throw lastError ?? new InvalidDataException("Subscription response did not contain any valid Clash config or proxy links.");
    }

    public static async Task<List<string>> FetchRemoteRuleSetAsync(
        string url,
        string target,
        int proxyPort,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Remote rule URL must begin with http:// or https://.");
        }

        var (body, _, status, _) = await FetchUrlWithProxyFallbackAsync(uri, "clash-verge/v2.0.2", proxyPort, ct).ConfigureAwait(false);
        if (status < 200 || status >= 300)
            throw new HttpRequestException($"Rule-set server returned HTTP {status}.");

        var rules = LocalRulesEngine.RuleListToClashRules(body, target);
        if (rules.Count == 0)
            throw new InvalidDataException("Remote rule-set response did not contain any valid rules.");
        return rules;
    }

    public static SubscriptionUserInfo? ParseSubscriptionUserInfo(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue)) return null;
        long? upload = null, download = null, total = null, expire = null;

        foreach (var part in headerValue.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].Trim().ToLowerInvariant();
            var rawVal = part[(eq + 1)..].Trim();
            if (!double.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) ||
                !double.IsFinite(num) || num < 0)
            {
                continue;
            }
            var floored = Math.Floor(num);
            var val = floored >= 9223372036854775808.0 ? long.MaxValue : (long)floored;
            switch (key)
            {
                case "upload": upload = val; break;
                case "download": download = val; break;
                case "total": total = val; break;
                case "expire": expire = val; break;
            }
        }

        if (upload == null && download == null && total == null && expire == null)
            return null;

        return new SubscriptionUserInfo
        {
            Upload = upload,
            Download = download,
            Total = total,
            Expire = expire
        };
    }

    private static async Task<(string Body, SubscriptionUserInfo? UserInfo, int StatusCode, bool UsedDirectFallback)> FetchUrlWithProxyFallbackAsync(
        Uri uri,
        string userAgent,
        int proxyPort,
        CancellationToken ct)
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
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back to direct connection
            }

            var directAfterProxy = await ExecuteGetAsync(uri, userAgent, 0, ct).ConfigureAwait(false);
            return (directAfterProxy.Body, directAfterProxy.UserInfo, directAfterProxy.StatusCode, true);
        }
        var direct = await ExecuteGetAsync(uri, userAgent, 0, ct).ConfigureAwait(false);
        return (direct.Body, direct.UserInfo, direct.StatusCode, false);
    }

    internal static Task<(string Body, SubscriptionUserInfo? UserInfo, int StatusCode)> ExecuteGetForTestAsync(
        Uri uri,
        string userAgent,
        int proxyPort,
        int bodyReadTimeoutMs,
        CancellationToken ct) =>
        ExecuteGetAsync(uri, userAgent, proxyPort, ct, bodyReadTimeoutMs);

    private static async Task<(string Body, SubscriptionUserInfo? UserInfo, int StatusCode)> ExecuteGetAsync(
        Uri uri,
        string userAgent,
        int proxyPort,
        CancellationToken ct,
        int? bodyReadTimeoutMs = null)
    {
        HttpClient client;
        HttpClient? ownedClient = null;
        if (proxyPort > 0)
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                UseProxy = true,
                Proxy = new WebProxy($"http://127.0.0.1:{proxyPort}")
            };
            ownedClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(25),
                MaxResponseContentBufferSize = MaxSubscriptionBytes
            };
            client = ownedClient;
        }
        else
        {
            client = DirectClient;
        }

        var readTimeout = TimeSpan.FromMilliseconds(bodyReadTimeoutMs ?? 15_000);
        var totalTimeout = TimeSpan.FromMilliseconds(bodyReadTimeoutMs.HasValue ? Math.Max(bodyReadTimeoutMs.Value * 2, 1000) : 25_000);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            req.Headers.TryAddWithoutValidation("Accept", "*/*");

            using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            totalCts.CancelAfter(totalTimeout);

            try
            {
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, totalCts.Token).ConfigureAwait(false);
                SubscriptionUserInfo? userInfo = null;
                if (resp.Headers.TryGetValues("subscription-userinfo", out var values))
                    userInfo = ParseSubscriptionUserInfo(values.FirstOrDefault());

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
                        if (ms.Length + read > MaxSubscriptionBytes)
                            throw new InvalidDataException("Response exceeds 32 MB limit.");
                        ms.Write(buffer, 0, read);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                return (text, userInfo, (int)resp.StatusCode);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out reading response from {uri.Host}.");
            }
        }
        finally
        {
            ownedClient?.Dispose();
        }
    }

    private static bool TryMaybeBase64Decode(string raw, out string decoded)
    {
        decoded = "";
        if (raw.IndexOfAny(['{', '}', ':', '"', '\'']) >= 0)
            return false;
        var compact = string.Concat(raw.Where(c => !char.IsWhiteSpace(c)));
        if (compact.Length < 12 || !CompactBase64Regex().IsMatch(compact))
            return false;

        try
        {
            var candidate = ShareLinkParser.Base64DecodeUtf8(compact);
            var printable = candidate.Count(c => c is >= ' ' and <= '~' or '\r' or '\n' or '\t');
            if (candidate.Length > 0 && printable >= candidate.Length * 0.7)
            {
                decoded = candidate;
                return true;
            }
        }
        catch
        {
            // Ignore non-base64 text
        }
        return false;
    }
}
