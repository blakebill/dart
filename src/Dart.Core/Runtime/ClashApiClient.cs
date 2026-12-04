using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Dart.Core.Models;
using Dart.Core.Serialization;

namespace Dart.Core.Runtime;

public sealed class ClashApiClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly HttpClient _streamHttp;
    private readonly ConcurrentDictionary<string, (int? Delay, long ExpiresAt, string TestUrl)> _primaryDelayCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (int? Delay, long ExpiresAt, string TestUrl)> _secondaryDelayCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int?> _sessionDelays = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<int?>> _inflightDelays = new(StringComparer.Ordinal);
    private long _delayCacheEpoch;

    private sealed record EndpointConfig(int Port, string Secret);

    private volatile EndpointConfig _endpoint = new(9090, "");

    public ClashApiClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 16,
            ConnectTimeout = TimeSpan.FromSeconds(3)
        };
        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 8 * 1024 * 1024
        };

        var streamHandler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(3)
        };
        _streamHttp = new HttpClient(streamHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public void Configure(int port, string secret)
    {
        _endpoint = new EndpointConfig(port, secret ?? "");
    }

    public void ClearDelayCaches()
    {
        Interlocked.Increment(ref _delayCacheEpoch);
        _primaryDelayCache.Clear();
        _secondaryDelayCache.Clear();
        _sessionDelays.Clear();
        _inflightDelays.Clear();
    }

    public int? GetCachedDelay(string nodeName)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_primaryDelayCache.TryGetValue(nodeName, out var entry) && entry.ExpiresAt > now)
            return entry.Delay;
        return null;
    }

    public bool TryGetSessionDelay(string nodeName, out int? delay) => _sessionDelays.TryGetValue(nodeName, out delay);

    internal void RecordSessionDelayForTest(string nodeName, int? delay) => _sessionDelays[nodeName] = delay is > 0 ? delay : null;

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath)
    {
        var ep = _endpoint;
        // Disable path/query canonicalization so escaped backslashes (%5C) and trailing dots in node names survive verbatim.
        var uri = new Uri($"http://127.0.0.1:{ep.Port}{relativePath}", new UriCreationOptions
        {
            DangerousDisablePathAndQueryCanonicalization = true
        });
        var req = new HttpRequestMessage(method, uri);
        if (!string.IsNullOrEmpty(ep.Secret))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.Secret);
        return req;
    }

    private static CancellationTokenSource CreateTimeoutCts(int timeoutMs, CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        return cts;
    }

    private async Task<T?> GetJsonAsync<T>(string path, JsonTypeInfo<T> typeInfo, int timeoutMs = 6000, bool ensureSuccess = true, bool nullOnUnsupported = false, CancellationToken ct = default)
    {
        using var cts = CreateTimeoutCts(timeoutMs, ct);
        using var req = CreateRequest(HttpMethod.Get, path);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (nullOnUnsupported && (int)resp.StatusCode is 404 or 405 or 501)
            return default;
        if (ensureSuccess) resp.EnsureSuccessStatusCode();
        else if (!resp.IsSuccessStatusCode) return default;
        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync(stream, typeInfo, cts.Token).ConfigureAwait(false);
    }

    private async Task SendJsonAsync<TReq>(HttpMethod method, string path, TReq body, JsonTypeInfo<TReq> typeInfo, int timeoutMs = 6000, CancellationToken ct = default)
    {
        using var cts = CreateTimeoutCts(timeoutMs, ct);
        var payload = JsonSerializer.Serialize(body, typeInfo);
        using var req = CreateRequest(method, path);
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    private async Task<bool> SendNoContentBoolAsync(HttpMethod method, string path, int timeoutMs = 6000, CancellationToken ct = default)
    {
        using var cts = CreateTimeoutCts(timeoutMs, ct);
        using var req = CreateRequest(method, path);
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        if ((int)resp.StatusCode is 404 or 405 or 501)
            return false;
        resp.EnsureSuccessStatusCode();
        return true;
    }

    private async Task<T> PostJsonWithErrorAsync<T>(string path, JsonTypeInfo<T> typeInfo, string label, int timeoutMs = 60_000, CancellationToken ct = default)
    {
        using var cts = CreateTimeoutCts(timeoutMs, ct);
        using var req = CreateRequest(HttpMethod.Post, path);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errMsg = ExtractApiErrorMessage(body);
            throw new HttpRequestException(
                string.IsNullOrWhiteSpace(errMsg) ? $"{label} returned HTTP {(int)resp.StatusCode}." : errMsg,
                null,
                resp.StatusCode);
        }
        return JsonSerializer.Deserialize(body, typeInfo)
            ?? throw new InvalidDataException($"{label} returned an empty response.");
    }

    public Task<ClashVersionResponse?> GetVersionAsync(CancellationToken ct = default) =>
        GetJsonAsync("/version", DartJsonContext.Default.ClashVersionResponse, ct: ct);

    public Task<ClashConfigsResponse?> GetConfigsAsync(int timeoutMs = 6000, CancellationToken ct = default) =>
        GetJsonAsync("/configs", DartJsonContext.Default.ClashConfigsResponse, timeoutMs, ct: ct);

    public Task PatchModeAsync(string mode, CancellationToken ct = default) =>
        SendJsonAsync(HttpMethod.Patch, "/configs", new Dictionary<string, string> { ["mode"] = mode }, DartJsonContext.Compact.DictionaryStringString, ct: ct);

    public Task PatchLogLevelAsync(string logLevel, CancellationToken ct = default) =>
        SendJsonAsync(HttpMethod.Patch, "/configs", new Dictionary<string, string> { ["log-level"] = logLevel }, DartJsonContext.Compact.DictionaryStringString, ct: ct);

    public async Task<bool> ReloadConfigsAsync(string yamlPayload, CancellationToken ct = default)
    {
        using var cts = CreateTimeoutCts(10_000, ct);
        var payload = JsonSerializer.Serialize(new Dictionary<string, string> { ["payload"] = yamlPayload }, DartJsonContext.Compact.DictionaryStringString);
        using var req = CreateRequest(HttpMethod.Put, "/configs?force=true");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    public async Task PatchTunMtuAsync(int mtu, CancellationToken ct = default)
    {
        var normalized = AppConstants.NormalizeTunMtu(mtu);
        using var cts = CreateTimeoutCts(6000, ct);
        var payload = $$"""{"tun-mtu":{{normalized}}}""";
        using var req = CreateRequest(HttpMethod.Patch, "/configs");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public Task<ClashProxyState?> GetProxyGroupAsync(string groupName, CancellationToken ct = default) =>
        GetJsonAsync($"/proxies/{Uri.EscapeDataString(groupName)}", DartJsonContext.Default.ClashProxyState, ensureSuccess: false, ct: ct);

    public async Task<Dictionary<string, ClashProxyState>?> GetAllProxyStatesAsync(CancellationToken ct = default) =>
        (await GetJsonAsync("/proxies", DartJsonContext.Default.ClashProxiesResponse, ensureSuccess: false, ct: ct).ConfigureAwait(false))?.Proxies;

    public Task SelectProxyAsync(string groupName, string targetName, CancellationToken ct = default) =>
        SendJsonAsync(HttpMethod.Put, $"/proxies/{Uri.EscapeDataString(groupName)}", new Dictionary<string, string> { ["name"] = targetName }, DartJsonContext.Compact.DictionaryStringString, ct: ct);

    public async Task<int?> TestNodeDelayAsync(
        string nodeName,
        string testUrl,
        int timeoutMs = 8000,
        bool force = false,
        bool isSecondary = false,
        CancellationToken ct = default)
    {
        var cache = isSecondary ? _secondaryDelayCache : _primaryDelayCache;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!force && cache.TryGetValue(nodeName, out var cached) && cached.ExpiresAt > now &&
            string.Equals(cached.TestUrl, testUrl, StringComparison.Ordinal))
        {
            return cached.Delay;
        }

        var epoch = Volatile.Read(ref _delayCacheEpoch);
        var inflightKey = $"{epoch}:{(isSecondary ? "2" : "1")}:{nodeName}:{testUrl}";
        var task = _inflightDelays.GetOrAdd(inflightKey, key => ExecuteDelayProbeAsync(key, epoch, nodeName, testUrl, timeoutMs, isSecondary, CancellationToken.None));
        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<int?> ExecuteDelayProbeAsync(
        string inflightKey,
        long cacheEpoch,
        string nodeName,
        string testUrl,
        int timeoutMs,
        bool isSecondary,
        CancellationToken ct)
    {
        var clamped = Math.Clamp(timeoutMs, 500, 60000);
        int? result = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(clamped + 2000);
            var path = $"/proxies/{Uri.EscapeDataString(nodeName)}/delay?url={Uri.EscapeDataString(testUrl)}&timeout={clamped}";
            using var req = CreateRequest(HttpMethod.Get, path);
            using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var dto = JsonSerializer.Deserialize(json, DartJsonContext.Default.ClashDelayResponse);
                if (dto is { Delay: > 0 })
                    result = dto.Delay;
            }
        }
        catch
        {
            result = null;
        }
        finally
        {
            _inflightDelays.TryRemove(inflightKey, out _);
        }

        if (Volatile.Read(ref _delayCacheEpoch) != cacheEpoch)
            return result;

        var cache = isSecondary ? _secondaryDelayCache : _primaryDelayCache;
        if (cache.Count >= 2048)
        {
            foreach (var k in cache.Keys.Take(256))
                cache.TryRemove(k, out _);
        }
        var ttl = result.HasValue
            ? (isSecondary ? 90_000L : 45_000L)
            : (isSecondary ? 12_000L : 8_000L);
        cache[nodeName] = (result, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + ttl, testUrl);
        if (!isSecondary) _sessionDelays[nodeName] = result;
        return result;
    }

    public async Task<(int? Primary, int? Secondary)> TestNodeDelayDualAsync(
        string nodeName,
        string primaryUrl,
        bool force = false,
        CancellationToken ct = default)
    {
        var t1 = TestNodeDelayAsync(nodeName, primaryUrl, 8000, force, isSecondary: false, ct);
        var t2 = TestNodeDelayAsync(nodeName, AppConstants.SmartSecondaryTestUrl, 8000, force, isSecondary: true, ct);
        await Task.WhenAll(t1, t2).ConfigureAwait(false);
        return (t1.Result, t2.Result);
    }

    public Task<ConnectionsResponse?> GetConnectionsRawAsync(CancellationToken ct = default) =>
        GetJsonAsync("/connections", DartJsonContext.Default.ConnectionsResponse, ensureSuccess: false, ct: ct);

    public async Task CloseConnectionAsync(string id, CancellationToken ct = default)
    {
        ValidateConnectionId(id);
        using var cts = CreateTimeoutCts(6000, ct);
        using var req = CreateRequest(HttpMethod.Delete, $"/connections/{Uri.EscapeDataString(id)}");
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<int> CloseConnectionsManyAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        var distinct = ids.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).Take(300).ToList();
        foreach (var id in distinct) ValidateConnectionId(id);

        var closed = 0;
        var errors = new List<Exception>();

        for (var offset = 0; offset < distinct.Count; offset += 8)
        {
            var chunk = distinct.Skip(offset).Take(8).ToArray();
            var tasks = chunk.Select(async id =>
            {
                try
                {
                    await CloseConnectionAsync(id, ct).ConfigureAwait(false);
                    Interlocked.Increment(ref closed);
                }
                catch (Exception ex)
                {
                    lock (errors) errors.Add(ex);
                }
            });
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        if (errors.Count > 0)
            throw new InvalidOperationException($"Failed to close {errors.Count} connection(s): {errors[0].Message}");
        return closed;
    }

    public async Task CloseAllConnectionsAsync(CancellationToken ct = default)
    {
        using var cts = CreateTimeoutCts(6000, ct);
        using var req = CreateRequest(HttpMethod.Delete, "/connections");
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public Task<bool> FlushDnsCacheAsync(CancellationToken ct = default) =>
        SendNoContentBoolAsync(HttpMethod.Post, "/cache/dns/flush", ct: ct);

    public Task<bool> FlushFakeIpCacheAsync(CancellationToken ct = default) =>
        SendNoContentBoolAsync(HttpMethod.Post, "/cache/fakeip/flush", ct: ct);

    public async Task<DnsRecordsSnapshot> GetDnsRecordsAsync(CancellationToken ct = default)
    {
        var snap = await GetJsonAsync("/fletch/dns/records", DartJsonContext.Default.DnsRecordsSnapshot, timeoutMs: 5000, nullOnUnsupported: true, ct: ct).ConfigureAwait(false);
        if (snap == null) return new DnsRecordsSnapshot { Supported = false };
        snap.Supported = true;
        return snap;
    }

    public Task<bool> ClearDnsRecordsAsync(CancellationToken ct = default) =>
        SendNoContentBoolAsync(HttpMethod.Delete, "/fletch/dns/records", timeoutMs: 5000, ct: ct);

    public async Task<List<ClashRuleItem>> GetLiveRulesAsync(CancellationToken ct = default) =>
        (await GetJsonAsync("/rules", DartJsonContext.Default.ClashRulesResponse, timeoutMs: 8000, ensureSuccess: false, ct: ct).ConfigureAwait(false))?.Rules ?? [];

    public async Task<List<ProxyNode>> GetProviderNodesAsync(CancellationToken ct = default)
    {
        using var cts = CreateTimeoutCts(8000, ct);
        using var req = CreateRequest(HttpMethod.Get, "/providers/proxies");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return [];

        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("providers", out var providersObj) || providersObj.ValueKind != JsonValueKind.Object)
            return [];

        var list = new List<ProxyNode>();
        foreach (var provProp in providersObj.EnumerateObject())
        {
            var provName = provProp.Name;
            if (provName.Equals("default", StringComparison.OrdinalIgnoreCase)) continue;
            if (!provProp.Value.TryGetProperty("proxies", out var arr) || arr.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var p in arr.EnumerateArray())
            {
                var name = p.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                var type = p.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(type)) continue;
                if (type.Equals("Direct", StringComparison.OrdinalIgnoreCase) ||
                    type.Equals("Reject", StringComparison.OrdinalIgnoreCase) ||
                    type.Equals("Selector", StringComparison.OrdinalIgnoreCase) ||
                    type.Equals("URLTest", StringComparison.OrdinalIgnoreCase) ||
                    type.Equals("Fallback", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                list.Add(new ProxyNode
                {
                    Name = name,
                    Type = type.ToLowerInvariant(),
                    Server = provName,
                    Port = 443,
                    ProviderName = provName
                });
            }
        }
        return list;
    }

    public Task<FletchInfoResponse?> GetFletchInfoAsync(CancellationToken ct = default) =>
        GetJsonAsync("/fletch/info", DartJsonContext.Default.FletchInfoResponse, timeoutMs: 4000, ensureSuccess: false, ct: ct);

    public Task<FletchGeodataCompileResult> CompileFletchGeoDataAsync(CancellationToken ct = default) =>
        PostJsonWithErrorAsync("/fletch/geodata/compile", DartJsonContext.Default.FletchGeodataCompileResult, "Fletch GeoData compile API", ct: ct);

    public Task<FletchGeodataInspectResult> ReloadFletchGeoDataAsync(CancellationToken ct = default) =>
        PostJsonWithErrorAsync("/fletch/geodata/reload", DartJsonContext.Default.FletchGeodataInspectResult, "Fletch GeoData reload API", ct: ct);

    private static string? ExtractApiErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("message", out var msgProp) &&
                msgProp.ValueKind == JsonValueKind.String)
            {
                return msgProp.GetString();
            }
        }
        catch { }
        return body.Trim();
    }

    public Task<DialFeedbackResponse?> GetDialFeedbackAsync(long sinceSeq, CancellationToken ct = default, bool useFletchEndpoint = false)
    {
        var path = useFletchEndpoint
            ? $"/fletch/dial-feedback?since={sinceSeq}&signals=1"
            : $"/dart/dial-feedback?since={sinceSeq}&signals=1";
        return GetJsonAsync(path, DartJsonContext.Default.DialFeedbackResponse, nullOnUnsupported: true, ct: ct);
    }

    private const int InitialTrafficBufferBytes = 4096;
    private const int MaxTrafficLineBytes = 65536;

    /// <summary>
    /// Zero-allocation UTF-8 JSON parser for Mihomo <c>/traffic</c> stream lines (<c>{"up":...,"down":...}</c>).
    /// </summary>
    internal static bool TryParseTrafficLine(ReadOnlySpan<byte> utf8Line, out long up, out long down)
    {
        up = 0;
        down = 0;

        var start = 0;
        var end = utf8Line.Length;
        while (start < end && utf8Line[start] <= (byte)' ') start++;
        while (end > start && utf8Line[end - 1] <= (byte)' ') end--;
        if (end - start < 2 || utf8Line[start] != (byte)'{')
            return false;

        var slice = utf8Line.Slice(start, end - start);
        try
        {
            var reader = new Utf8JsonReader(slice, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return false;

            var sawField = false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    return sawField;
                if (reader.TokenType != JsonTokenType.PropertyName)
                    continue;

                if (reader.ValueTextEquals("up"u8) || reader.ValueTextEquals("Up"u8))
                {
                    if (!reader.Read()) return false;
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var val))
                    {
                        up = val;
                        sawField = true;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("down"u8) || reader.ValueTextEquals("Down"u8))
                {
                    if (!reader.Read()) return false;
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var val))
                    {
                        down = val;
                        sawField = true;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else
                {
                    if (!reader.Read()) return false;
                    reader.Skip();
                }
            }
            return sawField;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async Task StreamTrafficAsync(Action<TrafficSample> onSample, CancellationToken ct)
    {
        long totalUp = 0, totalDown = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(InitialTrafficBufferBytes);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var req = CreateRequest(HttpMethod.Get, "/traffic");
                    using var resp = await _streamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

                    var buffered = 0;
                    var discardUntilNewline = false;

                    while (!ct.IsCancellationRequested)
                    {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readCts.CancelAfter(TimeSpan.FromSeconds(15));
                        var read = await stream.ReadAsync(buffer.AsMemory(buffered), readCts.Token).ConfigureAwait(false);
                        if (read == 0)
                        {
                            if (!discardUntilNewline && buffered > 0 &&
                                TryParseTrafficLine(buffer.AsSpan(0, buffered), out var tailUp, out var tailDown))
                            {
                                totalUp += Math.Max(0, tailUp);
                                totalDown += Math.Max(0, tailDown);
                                onSample(new TrafficSample(tailUp, tailDown, totalUp, totalDown));
                            }
                            break;
                        }

                        buffered += read;
                        var consumed = 0;

                        while (consumed < buffered)
                        {
                            var remaining = buffer.AsSpan(consumed, buffered - consumed);
                            var nlIdx = remaining.IndexOf((byte)'\n');
                            if (nlIdx < 0)
                                break;

                            if (discardUntilNewline)
                            {
                                discardUntilNewline = false;
                            }
                            else if (nlIdx > 0 && TryParseTrafficLine(remaining[..nlIdx], out var up, out var down))
                            {
                                totalUp += Math.Max(0, up);
                                totalDown += Math.Max(0, down);
                                onSample(new TrafficSample(up, down, totalUp, totalDown));
                            }

                            consumed += nlIdx + 1;
                        }

                        var leftover = buffered - consumed;
                        if (leftover > 0 && consumed > 0)
                            buffer.AsSpan(consumed, leftover).CopyTo(buffer);
                        buffered = leftover;

                        if (buffered == buffer.Length)
                        {
                            if (!discardUntilNewline && buffer.Length < MaxTrafficLineBytes)
                            {
                                var nextSize = Math.Min(MaxTrafficLineBytes, buffer.Length * 2);
                                var grown = ArrayPool<byte>.Shared.Rent(nextSize);
                                buffer.AsSpan(0, buffered).CopyTo(grown);
                                ArrayPool<byte>.Shared.Return(buffer);
                                buffer = grown;
                            }
                            else
                            {
                                discardUntilNewline = true;
                                buffered = 0;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Reconnect after 1s
                }

                try { await Task.Delay(1000, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static void ValidateConnectionId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 1024 || id.Any(char.IsControl))
            throw new ArgumentException("Invalid connection ID.");
    }

    public void Dispose()
    {
        _http.Dispose();
        _streamHttp.Dispose();
    }
}

public sealed class ConnectionSnapshotService
{
    public const int MaxUiConnections = 300;
    public const int MaxClosedHistory = 200;
    private const int MaxTrackedActive = 2048;

    private readonly record struct TrackedConn(ConnectionItem Item, long Up, long Down, long SampleAtMs);

    private readonly ClashApiClient _api;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateLock = new();
    private Dictionary<string, TrackedConn> _prevActive = new(StringComparer.Ordinal);
    private readonly LinkedList<ConnectionItem> _closedHistory = new();
    private List<ConnectionItem> _closedSnapshotCache = [];
    private bool _closedDirty;
    private volatile ConnectionSnapshotView? _cached;
    private volatile ConnectionSnapshotView? _lastSnapshot;
    private long _expiresAt;
    private long _invalidateVersion;
    private long _sequence;

    public ConnectionSnapshotService(ClashApiClient api)
    {
        _api = api;
    }

    /// <summary>
    /// Most recent snapshot kept in memory so UI navigation can populate Frame 0 synchronously
    /// while a fresh API poll runs in the background.
    /// </summary>
    public ConnectionSnapshotView? LastSnapshot => _lastSnapshot;

    public void Invalidate()
    {
        Interlocked.Increment(ref _invalidateVersion);
        _cached = null;
        Volatile.Write(ref _expiresAt, 0);
    }

    public void ClearLastSnapshot()
    {
        Interlocked.Increment(ref _invalidateVersion);
        _cached = null;
        _lastSnapshot = null;
        Volatile.Write(ref _expiresAt, 0);
    }

    public void ClearClosedHistory()
    {
        Interlocked.Increment(ref _invalidateVersion);
        lock (_stateLock)
        {
            _closedHistory.Clear();
            _closedSnapshotCache = [];
            _closedDirty = false;
            if (_lastSnapshot is { } last)
            {
                _lastSnapshot = new ConnectionSnapshotView
                {
                    Sequence = ++_sequence,
                    TotalConnections = last.TotalConnections,
                    Up = last.Up,
                    Down = last.Down,
                    TotalUpRate = last.TotalUpRate,
                    TotalDownRate = last.TotalDownRate,
                    Rows = last.Rows,
                    ClosedRows = []
                };
            }
        }
        _cached = null;
        Volatile.Write(ref _expiresAt, 0);
    }

    public void ResetSession()
    {
        Interlocked.Increment(ref _invalidateVersion);
        lock (_stateLock)
        {
            _prevActive.Clear();
            _closedHistory.Clear();
            _closedSnapshotCache = [];
            _closedDirty = false;
            _sequence++;
        }
        _cached = null;
        _lastSnapshot = null;
        Volatile.Write(ref _expiresAt, 0);
    }

    public void TrimForBackground() => ResetSession();

    public async Task<ConnectionSnapshotView> GetSnapshotAsync(CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var snap = _cached;
        if (snap != null && now < Volatile.Read(ref _expiresAt))
            return snap;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var existing = _cached;
            if (existing != null && now < Volatile.Read(ref _expiresAt))
                return existing;

            var fetchVersion = Volatile.Read(ref _invalidateVersion);
            var raw = await _api.GetConnectionsRawAsync(ct).ConfigureAwait(false);
            if (raw == null)
                return new ConnectionSnapshotView();

            var sampleNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var view = ProcessRawResponse(raw, sampleNow);
            if (Volatile.Read(ref _invalidateVersion) == fetchVersion)
            {
                _cached = view;
                _lastSnapshot = view;
                Volatile.Write(ref _expiresAt, sampleNow + 450);
            }
            return view;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal ConnectionSnapshotView ProcessRawResponse(ConnectionsResponse raw, long nowUnixMs)
    {
        var list = raw.Connections ?? [];
        var currentIds = new HashSet<string>(list.Count, StringComparer.Ordinal);
        foreach (var c in list)
        {
            if (c != null && !string.IsNullOrEmpty(c.Id) && c.Id.Length <= 1024)
                currentIds.Add(c.Id);
        }

        List<ConnectionItem> allProjected = new(list.Count);
        long totalDownRate = 0;
        long totalUpRate = 0;
        List<ConnectionItem> closedSnapshot;
        long seq;

        lock (_stateLock)
        {
            if (_prevActive.Count > 0)
            {
                foreach (var (prevId, prev) in _prevActive)
                {
                    if (!currentIds.Contains(prevId))
                    {
                        var closedItem = CloneForClosedHistory(prev.Item, nowUnixMs);
                        _closedHistory.AddFirst(closedItem);
                        while (_closedHistory.Count > MaxClosedHistory)
                            _closedHistory.RemoveLast();
                        _closedDirty = true;
                    }
                }
            }

            var nextActive = new Dictionary<string, TrackedConn>(Math.Min(list.Count, MaxTrackedActive), StringComparer.Ordinal);
            foreach (var c in list)
            {
                if (c == null) continue;
                TrackedConn prev = default;
                var hasPrev = !string.IsNullOrEmpty(c.Id) && c.Id.Length <= 1024 && _prevActive.TryGetValue(c.Id, out prev);
                var item = hasPrev ? ProjectSteadyRow(c, prev.Item) : ProjectNewRow(c);
                if (hasPrev)
                {
                    var elapsedMs = nowUnixMs - prev.SampleAtMs;
                    if (elapsedMs >= 150)
                    {
                        var downDelta = Math.Max(0, item.Download - prev.Down);
                        var upDelta = Math.Max(0, item.Upload - prev.Up);
                        item.DownloadRate = (long)(downDelta * 1000.0 / elapsedMs);
                        item.UploadRate = (long)(upDelta * 1000.0 / elapsedMs);
                    }
                    else
                    {
                        item.DownloadRate = prev.Item.DownloadRate;
                        item.UploadRate = prev.Item.UploadRate;
                    }
                }

                totalDownRate += item.DownloadRate;
                totalUpRate += item.UploadRate;
                allProjected.Add(item);
            }

            IEnumerable<ConnectionItem> trackSource = allProjected.Count <= MaxTrackedActive
                ? allProjected
                : allProjected
                    .OrderByDescending(static x => x.StartTicks)
                    .ThenByDescending(static x => x.Id, StringComparer.Ordinal)
                    .Take(MaxTrackedActive);
            foreach (var item in trackSource)
            {
                if (!string.IsNullOrEmpty(item.Id))
                    nextActive[item.Id] = new TrackedConn(item, item.Upload, item.Download, nowUnixMs);
            }

            _prevActive = nextActive;
            if (_closedDirty)
            {
                _closedSnapshotCache = [.. _closedHistory];
                _closedDirty = false;
            }
            closedSnapshot = _closedSnapshotCache;
            seq = ++_sequence;
        }

        allProjected.Sort(static (a, b) =>
        {
            var cmp = b.StartTicks.CompareTo(a.StartTicks);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(b.Start, a.Start);
            return cmp != 0 ? cmp : string.CompareOrdinal(b.Id, a.Id);
        });
        var uiRows = allProjected.Count <= MaxUiConnections
            ? allProjected
            : allProjected.GetRange(0, MaxUiConnections);

        return new ConnectionSnapshotView
        {
            Sequence = seq,
            TotalConnections = list.Count,
            Up = Math.Max(0, raw.UploadTotal),
            Down = Math.Max(0, raw.DownloadTotal),
            TotalUpRate = totalUpRate,
            TotalDownRate = totalDownRate,
            Rows = uiRows,
            ClosedRows = closedSnapshot
        };
    }

    private static ConnectionItem CloneForClosedHistory(ConnectionItem src, long closedAtUnixMs) => new()
    {
        Id = src.Id,
        Start = src.Start,
        StartTicks = src.StartTicks,
        CachedRouteClass = src.CachedRouteClass,
        CachedPrimaryOutbound = src.CachedPrimaryOutbound,
        Upload = src.Upload,
        Download = src.Download,
        Rule = src.Rule,
        RulePayload = src.RulePayload,
        Chains = src.Chains,
        Metadata = src.Metadata,
        UploadRate = 0,
        DownloadRate = 0,
        ClosedAtUnixMs = closedAtUnixMs
    };

    private static ConnectionItem ProjectSteadyRow(ConnectionItem c, ConnectionItem prev) => new()
    {
        Id = prev.Id,
        Start = prev.Start,
        StartTicks = prev.StartTicks,
        CachedRouteClass = prev.CachedRouteClass,
        CachedPrimaryOutbound = prev.CachedPrimaryOutbound,
        Upload = Math.Max(0, c.Upload),
        Download = Math.Max(0, c.Download),
        Rule = prev.Rule,
        RulePayload = prev.RulePayload,
        Chains = prev.Chains,
        Metadata = prev.Metadata
    };

    private static ConnectionItem ProjectNewRow(ConnectionItem c)
    {
        var item = new ConnectionItem
        {
            Id = c.Id.Length <= 1024 ? c.Id : "",
            Start = Bound(c.Start, 128),
            Upload = Math.Max(0, c.Upload),
            Download = Math.Max(0, c.Download),
            Rule = string.IsNullOrEmpty(c.RulePayload)
                ? Bound(c.Rule, 256)
                : Bound($"{c.Rule} · {c.RulePayload}", 256),
            RulePayload = Bound(c.RulePayload, 256),
            Chains = c.Chains.Take(16).Select(static x => Bound(x, 256)).ToList(),
            Metadata = new ConnectionMetadata
            {
                Host = Bound(c.Metadata?.Host, 1024),
                DestinationIp = Bound(c.Metadata?.DestinationIp, 128),
                DestinationPort = Bound(c.Metadata?.DestinationPort, 32),
                SourceIp = Bound(c.Metadata?.SourceIp, 128),
                SourcePort = Bound(c.Metadata?.SourcePort, 32),
                Type = Bound(c.Metadata?.Type, 64),
                Network = Bound(c.Metadata?.Network, 32),
                Process = Bound(c.Metadata?.Process, 256),
                ProcessPath = Bound(c.Metadata?.ProcessPath, 512)
            }
        };
        ConnectionAnalytics.EnsureStartTicks(item);
        ConnectionAnalytics.ClassifyRoute(item);
        ConnectionAnalytics.GetPrimaryOutbound(item);
        return item;
    }

    private static string Bound(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max]);
}
