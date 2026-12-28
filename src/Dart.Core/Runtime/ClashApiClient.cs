using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Dart.Core.Models;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Models.Rt;
using Hm = System.Net.Http.HttpMethod;
using Jc = Dart.Core.Serialization.DartJsonContext;

namespace Dart.Core.Runtime;

public sealed class ClashApiClient : IDisposable {
    private const int InitialTrafficBuf = 4096, MaxTrafficLine = 65536;
    private readonly record struct DelayEntry(int? Delay, long ExpiresAt, string TestUrl, long WriteSeq);
    private sealed record EndpointConfig(int Port, string Secret);

    private HttpClient _http = CreateHttp(5, 16, 8 * 1024 * 1024);
    private readonly HttpClient _streamHttp = CreateHttp(10);
    private readonly ConcurrentDictionary<string, DelayEntry> _priCache = new(ScOrd), _secCache = new(ScOrd);
    private readonly ConcurrentDictionary<string, int?> _sessionDelays = new(ScOrd);
    private readonly ConcurrentDictionary<string, Task<int?>> _inflight = new(ScOrd);
    private readonly Lock _sessionTotalsLock = new();
    private long _cacheEpoch, _cacheWriteSeq, _sessionTotalUp, _sessionTotalDown, _lastSessionSyncMs;
    private volatile EndpointConfig _endpoint = new(9090, "");
    private volatile bool _routeExplainUnsupported;
    private volatile bool _connectionsSummaryUnsupported;
    internal bool IsConnectionsSummaryUnsupportedForTest => _connectionsSummaryUnsupported;

    internal void ReplaceHttpHandlerForTest(HttpMessageHandler handler, bool disposeHandler = false) {
        var next = new HttpClient(handler, disposeHandler) { Timeout = Timeout.InfiniteTimeSpan };
        var prev = Interlocked.Exchange(ref _http, next);
        prev.Dispose();
    }

    private static HttpClient CreateHttp(int poolMin, int? maxConns = null, long? maxBuf = null) {
        var h = new SocketsHttpHandler {
            UseProxy = false, PooledConnectionLifetime = TimeSpan.FromMinutes(poolMin), ConnectTimeout = TimeSpan.FromSeconds(3)
        };
        if (maxConns.HasValue) h.MaxConnectionsPerServer = maxConns.Value;
        var c = new HttpClient(h) { Timeout = Timeout.InfiniteTimeSpan };
        if (maxBuf.HasValue) c.MaxResponseContentBufferSize = maxBuf.Value; return c;
    }

    public void Configure(int port, string secret) {
        _endpoint = new(port, secret ?? "");
        _routeExplainUnsupported = false;
        _connectionsSummaryUnsupported = false;
    }
    public (long TotalUp, long TotalDown) SessionTrafficTotals {
        get { lock (_sessionTotalsLock) return (_sessionTotalUp, _sessionTotalDown); }
    }
    internal long LastSessionTrafficSyncMs => Volatile.Read(ref _lastSessionSyncMs);
    public void ResetSessionTraffic() {
        lock (_sessionTotalsLock) (_sessionTotalUp, _sessionTotalDown) = (0, 0);
        Volatile.Write(ref _lastSessionSyncMs, 0);
        _routeExplainUnsupported = false;
        _connectionsSummaryUnsupported = false;
    }
    public (long TotalUp, long TotalDown) SyncSessionTraffic(long kernelUpTotal, long kernelDownTotal) {
        Volatile.Write(ref _lastSessionSyncMs, NowMs());
        lock (_sessionTotalsLock) {
            if (kernelUpTotal > _sessionTotalUp) _sessionTotalUp = kernelUpTotal;
            if (kernelDownTotal > _sessionTotalDown) _sessionTotalDown = kernelDownTotal;
            return (_sessionTotalUp, _sessionTotalDown);
        }
    }
    private (long TotalUp, long TotalDown) AddTrafficDelta(long upDelta, long downDelta) {
        lock (_sessionTotalsLock) {
            if (upDelta > 0) _sessionTotalUp += upDelta;
            if (downDelta > 0) _sessionTotalDown += downDelta;
            return (_sessionTotalUp, _sessionTotalDown);
        }
    }
    public void ClearDelayCaches() {
        Interlocked.Increment(ref _cacheEpoch); _priCache.Clear(); _secCache.Clear(); _sessionDelays.Clear(); _inflight.Clear();
    }
    public int? GetCachedDelay(string nodeName) =>
        _priCache.TryGetValue(nodeName, out var e) && e.ExpiresAt > NowMs() ? e.Delay : null;
    public bool TryGetSessionDelay(string nodeName, out int? delay) => _sessionDelays.TryGetValue(nodeName, out delay);
    internal void RecordSessionDelayForTest(string nodeName, int? delay) => _sessionDelays[nodeName] = delay is > 0 ? delay : null;
    public void Dispose() { _http.Dispose(); _streamHttp.Dispose(); }

    private HttpRequestMessage CreateReq(Hm method, string path) {
        var ep = _endpoint;
        var req = new HttpRequestMessage(method, new Uri($"http://127.0.0.1:{ep.Port}{path}",
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }));
        if (ep.Secret.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ep.Secret);
        return req;
    }

    private async Task<T?> SendJsonAsync<T>(Hm method, string path, JsonTypeInfo<T> ti, int ms = 6000, bool ensureOk = true,
        bool nullOnUnsup = false, string? errLabel = null, CancellationToken ct = default) {
        using var cts = TimeoutCts(ms, ct); using var req = CreateReq(method, path);
        try {
            using var resp = await CA(_http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token));
            if (nullOnUnsup && (int)resp.StatusCode is 404 or 405 or 501) return default;
            if (errLabel != null) {
                var body = await CA(resp.Content.ReadAsStringAsync(cts.Token));
                if (!resp.IsSuccessStatusCode) throw new HttpRequestException(
                    ExtractApiErrorMessage(body) is var e && HasText(e) ? e : $"{errLabel} returned HTTP {(int)resp.StatusCode}.",
                    null, resp.StatusCode);
                return JsonSerializer.Deserialize(body, ti) ?? throw new InvalidDataException($"{errLabel} returned an empty response.");
            }
            if (ensureOk) resp.EnsureSuccessStatusCode(); else if (!resp.IsSuccessStatusCode) return default;
            await using var s = await CA(resp.Content.ReadAsStreamAsync(cts.Token));
            return await CA(JsonSerializer.DeserializeAsync(s, ti, cts.Token));
        } catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) {
            throw new TimeoutException($"Controller API {method} {path} timed out after {ms}ms.", ex);
        }
    }
    internal async Task<bool> SendStatusAsync(Hm method, string path, string? json = null, int ms = 6000, bool ensureOk = true,
        bool falseOnUnsup = false, CancellationToken ct = default) {
        using var cts = TimeoutCts(ms, ct); using var req = CreateReq(method, path);
        if (json != null) req.Content = new StringContent(json, Utf8, "application/json");
        try {
            using var resp = await CA(_http.SendAsync(req, cts.Token));
            if (falseOnUnsup && (int)resp.StatusCode is 404 or 405 or 501) return false;
            if (ensureOk && !resp.IsSuccessStatusCode) {
                var body = await CA(resp.Content.ReadAsStringAsync(cts.Token));
                throw new HttpRequestException(
                    ExtractApiErrorMessage(body) is var e && HasText(e)
                        ? e
                        : $"Controller API {method} {path} returned HTTP {(int)resp.StatusCode}.",
                    null, resp.StatusCode);
            }
            return resp.IsSuccessStatusCode;
        } catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) {
            throw new TimeoutException($"Controller API {method} {path} timed out after {ms}ms.", ex);
        }
    }
    private Task<T?> GetAsync<T>(string path, JsonTypeInfo<T> ti, int ms = 6000, bool ok = true, bool unsup = false,
        CancellationToken ct = default) => SendJsonAsync(Hm.Get, path, ti, ms, ok, unsup, ct: ct);
    private static string KvJson(string k, string v) =>
        JsonSerializer.Serialize(new Dictionary<string, string> { [k] = v }, Jc.Compact.DictionaryStringString);

    public Task<ClashVersionResponse?> GetVersionAsync(CancellationToken ct = default) =>
        GetAsync("/version", Jc.Default.ClashVersionResponse, ct: ct);
    public Task<ClashConfigsResponse?> GetConfigsAsync(int timeoutMs = 6000, CancellationToken ct = default) =>
        GetAsync("/configs", Jc.Default.ClashConfigsResponse, timeoutMs, ct: ct);
    public Task PatchModeAsync(string mode, CancellationToken ct = default) =>
        SendStatusAsync(Hm.Patch, "/configs", KvJson("mode", mode), ct: ct);
    public Task PatchLogLevelAsync(string logLevel, CancellationToken ct = default) =>
        SendStatusAsync(Hm.Patch, "/configs", KvJson("log-level", logLevel), ct: ct);
    public Task<bool> ReloadConfigsAsync(string yamlPayload, CancellationToken ct = default) =>
        SendStatusAsync(Hm.Put, "/configs?force=true", KvJson("payload", yamlPayload), 10_000, false, ct: ct);
    public async Task<bool> VerifyRuntimeConfigAsync(string expectedMode, IReadOnlyCollection<string>? expectedProxyNames = null,
        int? expectedRuleCount = null, int timeoutMs = 2500, CancellationToken ct = default) {
        var ms = Math.Max(1, timeoutMs);
        using var sharedCts = TimeoutCts(ms, ct);
        var sharedCt = sharedCts.Token;
        try {
            var checkProxies = expectedProxyNames is { Count: > 0 };
            var checkRules = expectedRuleCount is > 0;
            var cfgTask = GetConfigsAsync(ms, sharedCt);
            var proxiesTask = checkProxies
                ? GetAllProxyStatesAsync(sharedCt)
                : Task.FromResult<Dictionary<string, ClashProxyState>?>(null);
            var rulesTask = checkRules
                ? GetLiveRulesAsync(sharedCt)
                : Task.FromResult<List<ClashRuleItem>>([]);
            await CA(Task.WhenAll(cfgTask, proxiesTask, rulesTask));
            var cfg = cfgTask.Result;
            if (cfg == null || !EqIc(cfg.Mode, expectedMode)) return false;
            if (checkProxies) {
                var proxies = proxiesTask.Result;
                if (proxies == null) return false;
                foreach (var name in expectedProxyNames!) if (HasText(name) && !proxies.ContainsKey(name)) return false;
            }
            if (checkRules && rulesTask.Result.Count != expectedRuleCount!.Value) return false;
            return true;
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch { return false; }
    }
    public Task PatchTunMtuAsync(int mtu, CancellationToken ct = default) =>
        SendStatusAsync(Hm.Patch, "/configs", $$"""{"tun-mtu":{{NormalizeTunMtu(mtu)}}}""", ct: ct);
    public Task PatchLanBindingAsync(bool allowLan, string bindAddress, CancellationToken ct = default) {
        var normBind = NormalizeBindAddress(bindAddress);
        return SendStatusAsync(Hm.Patch, "/configs",
            $$"""{"allow-lan":{{(allowLan ? "true" : "false")}},"bind-address":{{JsonSerializer.Serialize(normBind, Jc.Compact.String)}}}""",
            ct: ct);
    }
    public Task<ClashProxyState?> GetProxyGroupAsync(string groupName, CancellationToken ct = default) =>
        GetAsync($"/proxies/{Uri.EscapeDataString(groupName)}", Jc.Default.ClashProxyState, ok: false, ct: ct);
    public async Task<Dictionary<string, ClashProxyState>?> GetAllProxyStatesAsync(CancellationToken ct = default) =>
        (await CA(GetAsync("/proxies", Jc.Default.ClashProxiesResponse, ok: false, ct: ct)))?.Proxies;
    public Task SelectProxyAsync(string groupName, string targetName, CancellationToken ct = default) =>
        SendStatusAsync(Hm.Put, $"/proxies/{Uri.EscapeDataString(groupName)}", KvJson("name", targetName), ct: ct);
    public async Task<bool> UnpinSmartGroupAsync(string groupName = SmartGroup, CancellationToken ct = default) {
        var enc = Uri.EscapeDataString(groupName);
        if (await CA(SendStatusAsync(Hm.Delete, $"/proxies/{enc}/smart/pin", ms: 4000, ensureOk: false, falseOnUnsup: true, ct: ct)))
            return true;
        return await CA(SendStatusAsync(Hm.Put, $"/proxies/{enc}", KvJson("name", ""), ms: 4000, ensureOk: false, falseOnUnsup: true, ct: ct));
    }
    public Task<SmartInspectResponse?> GetSmartInspectAsync(
        string groupName = SmartGroup, int limit = 64, CancellationToken ct = default) =>
        GetAsync($"/proxies/{Uri.EscapeDataString(groupName)}/smart?limit={Math.Clamp(limit, 1, 256)}",
            Jc.Default.SmartInspectResponse, 4000, ok: false, unsup: true, ct: ct);
    public Task<SmartDecisionsResponse?> GetSmartDecisionsAsync(
        int limit = 64, string? groupName = null, CancellationToken ct = default) {
        var q = $"/smart/decisions?limit={Math.Clamp(limit, 1, 512)}";
        if (HasText(groupName)) q += $"&group={Uri.EscapeDataString(groupName.Trim())}";
        return GetAsync(q, Jc.Default.SmartDecisionsResponse, 4000, ok: false, unsup: true, ct: ct);
    }
    public Task<HaloHealthResponse?> GetHaloHealthAsync(CancellationToken ct = default) =>
        GetAsync("/halo/health", Jc.Default.HaloHealthResponse, 4000, ok: false, unsup: true, ct: ct);
    public Task<HaloStatsResponse?> GetHaloStatsAsync(CancellationToken ct = default) =>
        GetAsync("/halo/stats", Jc.Default.HaloStatsResponse, 4000, ok: false, unsup: true, ct: ct);
    public Task<HaloCarriersResponse?> GetHaloCarriersAsync(CancellationToken ct = default) =>
        GetAsync("/halo/carriers", Jc.Default.HaloCarriersResponse, 4000, ok: false, unsup: true, ct: ct);
    public Task<HaloPerformanceResponse?> GetHaloPerformanceAsync(CancellationToken ct = default) =>
        GetAsync("/halo/performance", Jc.Default.HaloPerformanceResponse, 4000, ok: false, unsup: true, ct: ct);
    public Task<ConnectionsResponse?> GetConnectionsRawAsync(CancellationToken ct = default) =>
        GetAsync("/connections", Jc.Default.ConnectionsResponse, ok: false, ct: ct);
    public async Task<ConnectionsSummaryResponse?> GetConnectionsSummaryAsync(CancellationToken ct = default) {
        if (!_connectionsSummaryUnsupported) {
            using var cts = TimeoutCts(6000, ct);
            using var req = CreateReq(Hm.Get, "/fletch/connections/summary");
            try {
                using var resp = await CA(_http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token));
                if ((int)resp.StatusCode is 404 or 405 or 501) {
                    _connectionsSummaryUnsupported = true;
                } else if (!resp.IsSuccessStatusCode) {
                    return null;
                } else {
                    await using var s = await CA(resp.Content.ReadAsStreamAsync(cts.Token));
                    return await CA(JsonSerializer.DeserializeAsync(s, Jc.Default.ConnectionsSummaryResponse, cts.Token));
                }
            } catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) {
                throw new TimeoutException("Controller API GET /fletch/connections/summary timed out after 6000ms.", ex);
            }
        }
        return await CA(GetConnectionsSummaryFallbackAsync(ct));
    }
    private async Task<ConnectionsSummaryResponse?> GetConnectionsSummaryFallbackAsync(CancellationToken ct) {
        using var cts = TimeoutCts(6000, ct);
        using var req = CreateReq(Hm.Get, "/connections");
        try {
            using var resp = await CA(_http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token));
            if (!resp.IsSuccessStatusCode) return null;
            await using var s = await CA(resp.Content.ReadAsStreamAsync(cts.Token));
            return await CA(ParseConnectionsSummaryStreamAsync(s, cts.Token));
        } catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) {
            throw new TimeoutException("Controller API GET /connections timed out after 6000ms.", ex);
        }
    }
    private enum SummaryProp : byte { None, UploadTotal, DownloadTotal, Connections }
    private struct ConnectionsSummaryParseState {
        public int Depth;
        public SummaryProp Prop;
        public bool InConnectionsArray, SawRoot;
        public long UploadTotal, DownloadTotal;
        public int ActiveConnections;
    }
    private static bool AsciiEqIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++) {
            byte ca = a[i], cb = b[i];
            if (ca == cb) continue;
            if ((uint)(ca - 'A') <= ('Z' - 'A')) ca = (byte)(ca | 0x20);
            if ((uint)(cb - 'A') <= ('Z' - 'A')) cb = (byte)(cb | 0x20);
            if (ca != cb) return false;
        }
        return true;
    }
    private static bool PropMatches(ref Utf8JsonReader r, ReadOnlySpan<byte> camelCaseUtf8) =>
        r.ValueTextEquals(camelCaseUtf8) || (!r.HasValueSequence && AsciiEqIgnoreCase(r.ValueSpan, camelCaseUtf8));
    private static bool TryReadInt64Token(ref Utf8JsonReader r, out long value) {
        value = 0;
        if (r.TokenType == JsonTokenType.Number) {
            if (r.TryGetInt64(out value)) return true;
            if (r.TryGetDouble(out var d) && double.IsFinite(d)) {
                value = Serialization.FlexibleReadCore.ClampDoubleToInt64(d);
                return true;
            }
            return false;
        }
        if (r.TokenType == JsonTokenType.String && !r.HasValueSequence) {
            var span = r.ValueSpan;
            int s = 0, e = span.Length;
            while (s < e && span[s] <= (byte)' ') s++;
            while (e > s && span[e - 1] <= (byte)' ') e--;
            if (e > s && Utf8Parser.TryParse(span[s..e], out long parsed, out var consumed) && consumed == e - s) {
                value = parsed;
                return true;
            }
        }
        return r.TokenType == JsonTokenType.Null;
    }
    private static int ConsumeConnectionsSummaryChunk(
        ReadOnlySpan<byte> span, bool isFinalBlock, ref JsonReaderState readerState, ref ConnectionsSummaryParseState st) {
        var r = new Utf8JsonReader(span, isFinalBlock, readerState);
        while (r.Read()) {
            var tok = r.TokenType;
            if (st.Depth == 0) {
                if (tok == JsonTokenType.StartObject) { st.SawRoot = true; st.Depth = 1; }
                continue;
            }
            if (st.Depth == 1) {
                if (tok == JsonTokenType.EndObject) { st.Depth = 0; continue; }
                if (tok == JsonTokenType.PropertyName) {
                    st.Prop = PropMatches(ref r, "uploadTotal"u8) ? SummaryProp.UploadTotal
                        : PropMatches(ref r, "downloadTotal"u8) ? SummaryProp.DownloadTotal
                        : PropMatches(ref r, "connections"u8) ? SummaryProp.Connections
                        : SummaryProp.None;
                    continue;
                }
                var prop = st.Prop;
                st.Prop = SummaryProp.None;
                if (prop == SummaryProp.UploadTotal) {
                    if (TryReadInt64Token(ref r, out var v)) st.UploadTotal = v;
                    else if (tok is JsonTokenType.StartObject or JsonTokenType.StartArray) st.Depth = 2;
                } else if (prop == SummaryProp.DownloadTotal) {
                    if (TryReadInt64Token(ref r, out var v)) st.DownloadTotal = v;
                    else if (tok is JsonTokenType.StartObject or JsonTokenType.StartArray) st.Depth = 2;
                } else if (prop == SummaryProp.Connections) {
                    if (tok == JsonTokenType.StartArray) {
                        st.InConnectionsArray = true;
                        st.Depth = 2;
                    } else if (tok == JsonTokenType.StartObject) {
                        st.Depth = 2;
                    }
                } else if (tok is JsonTokenType.StartObject or JsonTokenType.StartArray) {
                    st.Depth = 2;
                }
                continue;
            }
            if (st.Depth == 2 && st.InConnectionsArray) {
                if (tok == JsonTokenType.EndArray) {
                    st.InConnectionsArray = false;
                    st.Depth = 1;
                } else if (tok == JsonTokenType.StartObject) {
                    st.ActiveConnections++;
                    st.Depth = 3;
                } else if (tok == JsonTokenType.StartArray) {
                    st.Depth = 3;
                }
                continue;
            }
            if (tok is JsonTokenType.StartObject or JsonTokenType.StartArray) st.Depth++;
            else if (tok is JsonTokenType.EndObject or JsonTokenType.EndArray) st.Depth--;
        }
        readerState = r.CurrentState;
        return (int)r.BytesConsumed;
    }
    internal static async Task<ConnectionsSummaryResponse?> ParseConnectionsSummaryStreamAsync(Stream stream, CancellationToken ct = default) {
        const int InitialBuf = 16 * 1024, MaxBuf = 8 * 1024 * 1024;
        var buf = ArrayPool<byte>.Shared.Rent(InitialBuf);
        try {
            var readerState = new JsonReaderState(new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var parseState = default(ConnectionsSummaryParseState);
            int buffered = 0;
            while (true) {
                int read = await CA(stream.ReadAsync(buf.AsMemory(buffered), ct));
                bool isFinal = read == 0;
                buffered += read;
                int consumed;
                try {
                    consumed = ConsumeConnectionsSummaryChunk(buf.AsSpan(0, buffered), isFinal, ref readerState, ref parseState);
                } catch (JsonException) {
                    return null;
                }
                int left = buffered - consumed;
                if (left > 0 && consumed > 0) buf.AsSpan(consumed, left).CopyTo(buf);
                buffered = left;
                if (isFinal) break;
                if (buffered == buf.Length) {
                    if (buf.Length >= MaxBuf) return null;
                    var grown = ArrayPool<byte>.Shared.Rent(Math.Min(MaxBuf, buf.Length * 2));
                    buf.AsSpan(0, buffered).CopyTo(grown);
                    ArrayPool<byte>.Shared.Return(buf);
                    buf = grown;
                }
            }
            return parseState.SawRoot ? new() {
                UploadTotal = parseState.UploadTotal,
                DownloadTotal = parseState.DownloadTotal,
                ActiveConnections = parseState.ActiveConnections
            } : null;
        } finally {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
    public Task CloseConnectionAsync(string id, CancellationToken ct = default) {
        ValidateConnectionId(id); return SendStatusAsync(Hm.Delete, $"/connections/{Uri.EscapeDataString(id)}", ct: ct);
    }
    public Task CloseAllConnectionsAsync(CancellationToken ct = default) => SendStatusAsync(Hm.Delete, "/connections", ct: ct);
    public Task<bool> FlushDnsCacheAsync(CancellationToken ct = default) =>
        SendStatusAsync(Hm.Post, "/cache/dns/flush", falseOnUnsup: true, ct: ct);
    public Task<bool> FlushFakeIpCacheAsync(CancellationToken ct = default) =>
        SendStatusAsync(Hm.Post, "/cache/fakeip/flush", falseOnUnsup: true, ct: ct);
    public Task<bool> ClearDnsRecordsAsync(CancellationToken ct = default) =>
        SendStatusAsync(Hm.Delete, "/fletch/dns/records", ms: 5000, falseOnUnsup: true, ct: ct);
    public Task<FletchInfoResponse?> GetFletchInfoAsync(CancellationToken ct = default) =>
        GetAsync("/fletch/info", Jc.Default.FletchInfoResponse, 4000, false, ct: ct);
    public async Task<FletchRouteExplainResponse?> ExplainRouteAsync(FletchRouteExplainRequest body, CancellationToken ct = default) {
        if (_routeExplainUnsupported) return null;
        using var cts = TimeoutCts(4000, ct);
        using var req = CreateReq(Hm.Post, "/fletch/route/explain");
        req.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, Jc.Compact.FletchRouteExplainRequest));
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        try {
            using var resp = await CA(_http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token));
            if ((int)resp.StatusCode is 404 or 405 or 501) {
                _routeExplainUnsupported = true;
                return null;
            }
            if (!resp.IsSuccessStatusCode) return null;
            await using var s = await CA(resp.Content.ReadAsStreamAsync(cts.Token));
            return await CA(JsonSerializer.DeserializeAsync(s, Jc.Default.FletchRouteExplainResponse, cts.Token));
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch { return null; }
    }
    public Task<DialFeedbackResponse?> GetDialFeedbackAsync(long sinceSeq, CancellationToken ct = default) =>
        GetAsync($"/fletch/dial-feedback?since={sinceSeq}&signals=1", Jc.Default.DialFeedbackResponse, unsup: true, ct: ct);
    public async Task<List<ClashRuleItem>> GetLiveRulesAsync(CancellationToken ct = default) =>
        (await CA(GetAsync("/rules", Jc.Default.ClashRulesResponse, 8000, false, ct: ct)))?.Rules ?? [];
    public async Task<FletchGeodataInspectResult> ReloadFletchGeoDataAsync(CancellationToken ct = default) =>
        (await CA(SendJsonAsync(Hm.Post, "/fletch/geodata/reload", Jc.Default.FletchGeodataInspectResult, 60_000,
            errLabel: "Fletch GeoData reload API", ct: ct)))!;
    public async Task<DnsRecordsSnapshot> GetDnsRecordsAsync(CancellationToken ct = default) {
        var snap = await CA(GetAsync("/fletch/dns/records", Jc.Default.DnsRecordsSnapshot, 5000, unsup: true, ct: ct));
        if (snap != null) snap.Supported = true; return snap ?? new() { Supported = false };
    }
    public async Task<int?> TestNodeDelayAsync(string nodeName, string testUrl, int timeoutMs = 8000, bool force = false,
        bool isSecondary = false, CancellationToken ct = default) {
        var cache = isSecondary ? _secCache : _priCache;
        if (!force && cache.TryGetValue(nodeName, out var c) && c.ExpiresAt > NowMs() && Eq(c.TestUrl, testUrl)) return c.Delay;
        var clamped = Math.Clamp(timeoutMs, 500, 60_000); var epoch = Volatile.Read(ref _cacheEpoch);
        var key = $"{epoch}:{(isSecondary ? "2" : "1")}:{clamped}:{nodeName}:{testUrl}";
        var task = _inflight.GetOrAdd(key, k => ProbeDelayAsync(k, epoch, nodeName, testUrl, clamped, isSecondary));
        return await CA(task.WaitAsync(ct));
    }
    private async Task<int?> ProbeDelayAsync(
        string key, long epoch, string nodeName, string testUrl, int clamped, bool isSecondary) {
        var startSeq = Volatile.Read(ref _cacheWriteSeq); int? res = null;
        try {
            var path = $"/proxies/{Uri.EscapeDataString(nodeName)}/delay?url={Uri.EscapeDataString(testUrl)}&timeout={clamped}";
            if (await CA(GetAsync(path, Jc.Default.ClashDelayResponse, clamped + 2000, false)) is { Delay: > 0 } dto) res = dto.Delay;
        } catch { res = null; } finally { _inflight.TryRemove(key, out _); }
        if (Volatile.Read(ref _cacheEpoch) != epoch) return res;
        var cache = isSecondary ? _secCache : _priCache; var now = NowMs();
        if (cache.Count >= 2048) { var ev = 0; foreach (var k in cache.Keys) { cache.TryRemove(k, out _); if (++ev >= 256) break; } }
        var ttl = res.HasValue ? (isSecondary ? 90_000L : 45_000L) : (isSecondary ? 12_000L : 8_000L);
        DelayEntry stored;
        if (res.HasValue) stored = cache[nodeName] = new(res, now + ttl, testUrl, Interlocked.Increment(ref _cacheWriteSeq));
        else {
            var entry = new DelayEntry(null, now + ttl, testUrl, 0);
            stored = cache.AddOrUpdate(nodeName, entry, (_, cur) =>
                cur.Delay.HasValue && cur.ExpiresAt > now && Eq(cur.TestUrl, testUrl) && cur.WriteSeq > startSeq ? cur : entry);
        }
        if (!isSecondary) {
            if (res.HasValue) _sessionDelays[nodeName] = res;
            else if (!stored.Delay.HasValue) _sessionDelays.AddOrUpdate(nodeName, (int?)null, (_, cur) =>
                cur.HasValue && cache.TryGetValue(nodeName, out var e) && e.Delay.HasValue && e.ExpiresAt > NowMs()
                && Eq(e.TestUrl, testUrl) && e.WriteSeq > startSeq ? cur : null);
        }
        return res;
    }
    public async Task<(int? Primary, int? Secondary)> TestNodeDelayDualAsync(
        string nodeName, string primaryUrl, bool force = false, CancellationToken ct = default) {
        var (t1, t2) = (TestNodeDelayAsync(nodeName, primaryUrl, 8000, force, false, ct),
            TestNodeDelayAsync(nodeName, SmartSecondaryTestUrl, 8000, force, true, ct));
        await CA(Task.WhenAll(t1, t2)); return (t1.Result, t2.Result);
    }
    public async Task<int> CloseConnectionsManyAsync(IReadOnlyList<string> ids, CancellationToken ct = default) {
        HashSet<string> seen = new(ScOrd); List<string> distinct = new(Math.Min(ids.Count, 300));
        for (var i = 0; i < ids.Count && distinct.Count < 300; i++)
            if (HasText(ids[i]) && seen.Add(ids[i])) { ValidateConnectionId(ids[i]); distinct.Add(ids[i]); }
        var closed = 0; List<Exception> errors = [];
        var po = new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct };
        await CA(Parallel.ForEachAsync(distinct, po, async (id, token) => {
            try { await CA(CloseConnectionAsync(id, token)); Interlocked.Increment(ref closed); } catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; } catch (Exception ex) { lock (errors) errors.Add(ex); }
        }));
        if (errors.Count > 0)
            throw new InvalidOperationException($"Failed to close {errors.Count} connection(s): {errors[0].Message}");
        return closed;
    }
    public async Task<List<ProxyNode>> GetProviderNodesAsync(CancellationToken ct = default) {
        using var cts = TimeoutCts(8000, ct); using var req = CreateReq(Hm.Get, "/providers/proxies");
        try {
            using var resp = await CA(_http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token));
            if (!resp.IsSuccessStatusCode) return [];
            await using var stream = await CA(resp.Content.ReadAsStreamAsync(cts.Token));
            using var doc = await CA(JsonDocument.ParseAsync(stream, cancellationToken: cts.Token));
            if (!doc.RootElement.TryGetProperty("providers", out var provs) || provs.ValueKind != JsonValueKind.Object) return [];
            List<ProxyNode> list = [];
            foreach (var prov in provs.EnumerateObject()) {
                if (prov.Name.Equals("default", IC)
                    || !prov.Value.TryGetProperty("proxies", out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
                foreach (var p in arr.EnumerateArray()) {
                    var name = p.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    var type = (p.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "").ToLowerInvariant();
                    if (Blank(name) || Blank(type) || type is "direct" or "reject" or "selector" or "urltest" or "fallback") continue;
                    list.Add(new() { Name = name, Type = type, Server = prov.Name, Port = 443, ProviderName = prov.Name });
                }
            }
            return list;
        } catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) {
            throw new TimeoutException("Controller API GET /providers/proxies timed out after 8000ms.", ex);
        }
    }
    private static string? ExtractApiErrorMessage(string? body) => Blank(body) ? null : Try(() => {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("message", out var m)
            && m.ValueKind == JsonValueKind.String ? m.GetString() : body.Trim();
    }, body.Trim());
    internal static bool TryParseTrafficLine(ReadOnlySpan<byte> utf8Line, out long up, out long down) {
        up = down = 0; int s = 0, e = utf8Line.Length;
        while (s < e && utf8Line[s] <= (byte)' ') s++; while (e > s && utf8Line[e - 1] <= (byte)' ') e--;
        if (e - s < 2 || utf8Line[s] != (byte)'{') return false;
        try {
            var r = new Utf8JsonReader(utf8Line[s..e], true, default);
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return false;
            var saw = false;
            while (r.Read() && r.TokenType != JsonTokenType.EndObject) {
                if (r.TokenType != JsonTokenType.PropertyName) continue;
                bool isUp = r.ValueTextEquals("up"u8) || r.ValueTextEquals("Up"u8);
                bool isDown = !isUp && (r.ValueTextEquals("down"u8) || r.ValueTextEquals("Down"u8));
                if (!r.Read()) return false;
                if ((isUp || isDown) && r.TokenType == JsonTokenType.Number && r.TryGetInt64(out var val)) {
                    if (isUp) up = val; else down = val; saw = true;
                } else r.Skip();
            }
            return saw;
        } catch (JsonException) { return false; }
    }

    public async Task StreamTrafficAsync(Action<TrafficSample> onSample, CancellationToken ct) {
        var buf = ArrayPool<byte>.Shared.Rent(InitialTrafficBuf);
        try {
            while (!ct.IsCancellationRequested) {
                try {
                    using var req = CreateReq(Hm.Get, "/traffic");
                    using var resp = await CA(_streamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct));
                    resp.EnsureSuccessStatusCode(); await using var stream = await CA(resp.Content.ReadAsStreamAsync(ct));
                    int buffered = 0; var discard = false; using var readCts = new CancellationTokenSource();
                    using var reg = ct.Register(static s => ((CancellationTokenSource)s!).Cancel(), readCts);
                    void Emit(ReadOnlySpan<byte> line) {
                        if (!TryParseTrafficLine(line, out var u, out var d)) return;
                        var (totUp, totDown) = AddTrafficDelta(u, d);
                        onSample(new(u, d, totUp, totDown));
                    }
                    while (!ct.IsCancellationRequested) {
                        readCts.CancelAfter(TimeSpan.FromSeconds(15));
                        var read = await CA(stream.ReadAsync(buf.AsMemory(buffered), readCts.Token));
                        readCts.CancelAfter(Timeout.InfiniteTimeSpan);
                        if (read == 0) { if (!discard && buffered > 0) Emit(buf.AsSpan(0, buffered)); break; }
                        buffered += read; var consumed = 0;
                        while (consumed < buffered) {
                            var rem = buf.AsSpan(consumed, buffered - consumed); var nl = rem.IndexOf((byte)'\n'); if (nl < 0) break;
                            if (discard) discard = false; else if (nl > 0) Emit(rem[..nl]); consumed += nl + 1;
                        }
                        var left = buffered - consumed; if (left > 0 && consumed > 0) buf.AsSpan(consumed, left).CopyTo(buf);
                        if ((buffered = left) < buf.Length) continue;
                        if (!discard && buf.Length < MaxTrafficLine) {
                            var grown = ArrayPool<byte>.Shared.Rent(Math.Min(MaxTrafficLine, buf.Length * 2));
                            buf.AsSpan(0, buffered).CopyTo(grown); ArrayPool<byte>.Shared.Return(buf); buf = grown;
                        } else (discard, buffered) = (true, 0);
                    }
                } catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; } catch { }
                try { await CA(Task.Delay(1000, ct)); } catch (OperationCanceledException) { break; }
            }
        } finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    public static void ValidateConnectionId(string id) {
        if (Blank(id) || id.Length > 1024) throw new ArgumentException("Invalid connection ID.");
        for (var i = 0; i < id.Length; i++) if (char.IsControl(id[i])) throw new ArgumentException("Invalid connection ID.");
    }
}

public sealed class ConnectionSnapshotService(ClashApiClient api) {
    public const int MaxUiConnections = 300, MaxClosedHistory = 200;
    private const int MaxTrackedActive = 2048;
    private struct TrackedConn { public ConnectionItem Template; public long Up, Down, UpRate, DownRate, SampleAtMs, SeenTick; }
    private readonly record struct RowRef(ConnectionItem Template, long Up, long Down, long UpRate, long DownRate);
    private readonly struct RowRefStartDescComparer : IComparer<RowRef> {
        public int Compare(RowRef a, RowRef b) => b.Template.StartTicks.CompareTo(a.Template.StartTicks) is not 0 and var c1 ? c1
            : a.Template.StartTicks == 0 && string.CompareOrdinal(b.Template.Start, a.Template.Start) is not 0 and var c2 ? c2
            : string.CompareOrdinal(b.Template.Id, a.Template.Id);
    }
    private static void SelectTopK<T, TCmp>(Span<T> a, int k, TCmp cmp) where TCmp : struct, IComparer<T> {
        int lo = 0, hi = a.Length - 1;
        while (lo < hi) {
            int mid = lo + ((hi - lo) >> 1);
            if (cmp.Compare(a[mid], a[lo]) < 0) (a[lo], a[mid]) = (a[mid], a[lo]);
            if (cmp.Compare(a[hi], a[lo]) < 0) (a[lo], a[hi]) = (a[hi], a[lo]);
            if (cmp.Compare(a[hi], a[mid]) < 0) (a[mid], a[hi]) = (a[hi], a[mid]);
            var pivot = a[mid]; int i = lo, j = hi;
            while (i <= j) {
                while (cmp.Compare(a[i], pivot) < 0) i++;
                while (cmp.Compare(a[j], pivot) > 0) j--;
                if (i <= j) { (a[i], a[j]) = (a[j], a[i]); i++; j--; }
            }
            if (k <= j) hi = j; else if (k >= i) lo = i; else return;
        }
    }

    private readonly SemaphoreSlim _gate = new(1, 1), _summaryGate = new(1, 1); private readonly Lock _stateLock = new();
    private readonly Dictionary<string, TrackedConn> _active = new(ScOrd);
    private readonly List<string> _staleKeys = [];
    private readonly ConnectionItem[] _closedRing = new ConnectionItem[MaxClosedHistory];
    private int _closedNext, _closedCount; private List<ConnectionItem> _closedCache = []; private bool _closedDirty;
    private volatile ConnectionSnapshotView? _cached, _lastSnapshot;
    private volatile ConnectionSummaryView? _summaryCached;
    private long _expiresAt, _summaryExpiresAt, _invVer, _resetEpoch, _seq, _activeTick;

    public ConnectionSnapshotView? LastSnapshot => _lastSnapshot;
    internal int TrackedActiveCountForTest => _active.Count;
    internal int ClosedCountForTest => _closedCount;
    public void Invalidate() {
        Interlocked.Increment(ref _invVer);
        _cached = null; Volatile.Write(ref _expiresAt, 0);
        _summaryCached = null; Volatile.Write(ref _summaryExpiresAt, 0);
    }
    public void TrimForBackground() => ResetSession();
    private void ClearClosedLocked() {
        Array.Clear(_closedRing); (_closedNext, _closedCount, _closedCache, _closedDirty) = (0, 0, [], false);
    }
    public void ClearClosedHistory() {
        lock (_stateLock) {
            ClearClosedLocked();
            if (_lastSnapshot is { } l) _lastSnapshot = new() {
                Sequence = ++_seq, TotalConnections = l.TotalConnections, Up = l.Up, Down = l.Down,
                TotalUpRate = l.TotalUpRate, TotalDownRate = l.TotalDownRate, Rows = l.Rows, ClosedRows = []
            };
            Invalidate();
        }
    }
    public void ResetSession() {
        lock (_stateLock) {
            Interlocked.Increment(ref _resetEpoch); _active.Clear(); _staleKeys.Clear(); _activeTick = 0; ClearClosedLocked(); _seq++; _lastSnapshot = null; Invalidate();
        }
    }
    public async Task<ConnectionSummaryView> GetSummaryAsync(CancellationToken ct = default) {
        var now = NowMs();
        if (_cached is { } snap && now < Volatile.Read(ref _expiresAt))
            return new() { TotalConnections = snap.TotalConnections, Up = snap.Up, Down = snap.Down };
        if (_summaryCached is { } sum && now < Volatile.Read(ref _summaryExpiresAt))
            return sum;
        await CA(_summaryGate.WaitAsync(ct));
        try {
            now = NowMs();
            if (_cached is { } exSnap && now < Volatile.Read(ref _expiresAt))
                return new() { TotalConnections = exSnap.TotalConnections, Up = exSnap.Up, Down = exSnap.Down };
            if (_summaryCached is { } exSum && now < Volatile.Read(ref _summaryExpiresAt))
                return exSum;
            long ver = Volatile.Read(ref _invVer), epoch = Volatile.Read(ref _resetEpoch);
            if (await CA(api.GetConnectionsSummaryAsync(ct)) is not { } raw) return new();
            if (Volatile.Read(ref _resetEpoch) != epoch) return new();
            var (totUp, totDown) = api.SyncSessionTraffic(Math.Max(0, raw.UploadTotal), Math.Max(0, raw.DownloadTotal));
            var view = new ConnectionSummaryView {
                TotalConnections = Math.Max(0, raw.ActiveConnections),
                Up = totUp,
                Down = totDown
            };
            if (Volatile.Read(ref _invVer) == ver && Volatile.Read(ref _resetEpoch) == epoch) {
                _summaryCached = view; Volatile.Write(ref _summaryExpiresAt, NowMs() + 450);
            }
            return view;
        } finally { _summaryGate.Release(); }
    }
    public async Task<ConnectionSnapshotView> GetSnapshotAsync(CancellationToken ct = default) {
        if (_cached is { } snap && NowMs() < Volatile.Read(ref _expiresAt)) return snap;
        await CA(_gate.WaitAsync(ct));
        try {
            if (_cached is { } ex && NowMs() < Volatile.Read(ref _expiresAt)) return ex;
            long ver = Volatile.Read(ref _invVer), epoch = Volatile.Read(ref _resetEpoch);
            if (await CA(api.GetConnectionsRawAsync(ct)) is not { } raw) return new();
            var sampleNow = NowMs(); var view = ProcessRawResponse(raw, sampleNow, epoch);
            if (Volatile.Read(ref _invVer) == ver && Volatile.Read(ref _resetEpoch) == epoch) {
                _cached = _lastSnapshot = view; Volatile.Write(ref _expiresAt, sampleNow + 450);
            }
            return view;
        } finally { _gate.Release(); }
    }

    internal ConnectionSnapshotView ProcessRawResponse(ConnectionsResponse raw, long nowUnixMs, long? expectedResetEpoch = null) {
        var list = raw.Connections ?? []; var buf = ArrayPool<RowRef>.Shared.Rent(Math.Max(1, list.Count));
        long downRate = 0, upRate = 0, seq; int count = 0; List<ConnectionItem> rows, closedSnap;
        try {
            lock (_stateLock) {
                if (expectedResetEpoch.HasValue && _resetEpoch != expectedResetEpoch.Value) return new() { Sequence = _seq };
                long tick = ++_activeTick; int activeTouched = 0; _active.EnsureCapacity(Math.Min(list.Count, MaxTrackedActive));
                foreach (var c in CollectionsMarshal.AsSpan(list)) {
                    if (c == null) continue;
                    RowRef rr;
                    if (!string.IsNullOrEmpty(c.Id) && c.Id.Length <= 1024) {
                        ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_active, c.Id, out var exists);
                        if (exists && slot.SeenTick != tick) {
                            long up = Math.Max(0, c.Upload), down = Math.Max(0, c.Download), ms = nowUnixMs - slot.SampleAtMs;
                            long dRate = ms >= 150 ? (long)(Math.Max(0, down - slot.Down) * 1000.0 / ms) : slot.DownRate;
                            long uRate = ms >= 150 ? (long)(Math.Max(0, up - slot.Up) * 1000.0 / ms) : slot.UpRate;
                            slot.Up = up; slot.Down = down; slot.UpRate = uRate; slot.DownRate = dRate;
                            slot.SampleAtMs = nowUnixMs; slot.SeenTick = tick; activeTouched++; rr = new(slot.Template, up, down, uRate, dRate);
                        } else {
                            var item = SanitizeNewRow(c); rr = new(item, item.Upload, item.Download, 0, 0);
                            if (!exists) {
                                slot = new() { Template = item, Up = item.Upload, Down = item.Download, SampleAtMs = nowUnixMs, SeenTick = tick };
                                activeTouched++;
                            }
                        }
                    } else { var item = SanitizeNewRow(c); rr = new(item, item.Upload, item.Download, 0, 0); }
                    downRate += rr.DownRate; upRate += rr.UpRate; buf[count++] = rr;
                }
                if (_active.Count > activeTouched) {
                    _staleKeys.Clear();
                    foreach (var (k, v) in _active) if (v.SeenTick != tick) {
                        _closedRing[_closedNext] = CloneRow(v.Template, v.Up, v.Down, 0, 0, nowUnixMs);
                        _closedNext = (_closedNext + 1) % MaxClosedHistory; if (_closedCount < MaxClosedHistory) _closedCount++;
                        _staleKeys.Add(k);
                    }
                    foreach (var k in _staleKeys) _active.Remove(k);
                    if (_staleKeys.Count > 0) _closedDirty = true;
                }
                var span = buf.AsSpan(0, count);
                if (_active.Count > MaxTrackedActive) {
                    if (count > MaxTrackedActive) SelectTopK(span, MaxTrackedActive - 1, default(RowRefStartDescComparer));
                    var keep = new HashSet<string>(MaxTrackedActive, ScOrd);
                    for (int i = 0, lim = Math.Min(count, MaxTrackedActive); i < lim; i++)
                        if (!string.IsNullOrEmpty(span[i].Template.Id)) keep.Add(span[i].Template.Id);
                    _staleKeys.Clear(); foreach (var k in _active.Keys) if (!keep.Contains(k)) _staleKeys.Add(k);
                    foreach (var k in _staleKeys) _active.Remove(k);
                }
                int uiCount = Math.Min(count, MaxUiConnections);
                if (count > MaxUiConnections) SelectTopK(span, MaxUiConnections - 1, default(RowRefStartDescComparer));
                var uiSpan = span[..uiCount]; uiSpan.Sort(default(RowRefStartDescComparer));
                rows = new List<ConnectionItem>(uiCount);
                foreach (ref readonly var r in uiSpan) rows.Add(CloneRow(r.Template, r.Up, r.Down, r.UpRate, r.DownRate));
                if (_closedDirty) {
                    var s = new List<ConnectionItem>(_closedCount);
                    for (var i = 0; i < _closedCount; i++) s.Add(_closedRing[(_closedNext - 1 - i + MaxClosedHistory) % MaxClosedHistory]);
                    (_closedCache, _closedDirty) = (s, false);
                }
                (closedSnap, seq) = (_closedCache, ++_seq);
            }
        } finally { Array.Clear(buf, 0, count); ArrayPool<RowRef>.Shared.Return(buf); }
        var (totUp, totDown) = api.SyncSessionTraffic(Math.Max(0, raw.UploadTotal), Math.Max(0, raw.DownloadTotal));
        return new() {
            Sequence = seq, TotalConnections = list.Count, Up = totUp, Down = totDown,
            TotalUpRate = upRate, TotalDownRate = downRate, ClosedRows = closedSnap, Rows = rows
        };
    }

    private static ConnectionItem CloneRow(ConnectionItem s, long up, long down, long upRate = 0, long downRate = 0, long closedAt = 0) => new() {
        Id = s.Id, Start = s.Start, StartTicks = s.StartTicks, CachedRoute = s.CachedRoute, CachedOutbound = s.CachedOutbound,
        CachedProcessName = s.CachedProcessName, CachedHostOrIp = s.CachedHostOrIp, Upload = up, Download = down,
        UploadRate = upRate, DownloadRate = downRate, Rule = s.Rule, RulePayload = s.RulePayload,
        Chains = s.Chains, Metadata = s.Metadata, ClosedAtUnixMs = closedAt
    };

    private static ConnectionItem SanitizeNewRow(ConnectionItem c) {
        c.Id = c.Id.Length <= 1024 ? c.Id : ""; c.Start = Bound(c.Start, 128);
        c.Upload = Math.Max(0, c.Upload); c.Download = Math.Max(0, c.Download); c.RulePayload = Bound(c.RulePayload, 256);
        c.Rule = string.IsNullOrEmpty(c.RulePayload) || c.Rule.Contains(" · ", Ord)
            ? Bound(c.Rule, 256) : Bound($"{c.Rule} · {c.RulePayload}", 256);
        if (c.Chains.Count > 16) c.Chains.RemoveRange(16, c.Chains.Count - 16);
        int w = 0;
        for (var i = 0; i < c.Chains.Count; i++) {
            var ch = Bound(Converter.CoreConfigBuilder.StripInternalDialPrefix(c.Chains[i] ?? ""), 256);
            if (w > 0 && string.Equals(c.Chains[w - 1], ch, Ord)) continue;
            c.Chains[w++] = ch;
        }
        if (w < c.Chains.Count) c.Chains.RemoveRange(w, c.Chains.Count - w);
        var m = c.Metadata ??= new();
        m.Host = Bound(m.Host, 1024); m.DestinationIp = Bound(m.DestinationIp, 128); m.DestinationPort = Bound(m.DestinationPort, 32);
        m.SourceIp = Bound(m.SourceIp, 128); m.SourcePort = Bound(m.SourcePort, 32); m.Type = Bound(m.Type, 64);
        m.Network = Bound(m.Network, 32); m.Process = Bound(m.Process, 256); m.ProcessPath = Bound(m.ProcessPath, 512);
        ConnectionAnalytics.EnsureStartTicks(c); ConnectionAnalytics.ClassifyRoute(c); ConnectionAnalytics.GetPrimaryOutbound(c);
        ConnectionAnalytics.GetProcessName(c); ConnectionAnalytics.GetHostOrIp(c); return c;
    }
    private static string Bound(string? s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];
}
