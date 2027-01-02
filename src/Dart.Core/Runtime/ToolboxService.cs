using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Models.Rt;
using Bp = System.Buffers.Binary.BinaryPrimitives;
using Ccb = Dart.Core.Converter.CoreConfigBuilder;
using Fu = Dart.Core.Storage.FileUtils;
using Jc = Dart.Core.Serialization.DartJsonContext;

namespace Dart.Core.Runtime;

public sealed partial class ToolboxService(
    AppStore store, CoreManager core, ClashApiClient api,
    Func<Task<(HydratedSubscription Profile, BuiltCoreConfig Built)>> buildCurrentConfig) {
    private readonly record struct Hit(int Idx, string Type, string Payload, string Target);
    private readonly Lock _secretCacheLock = new();
    private (long SecretVer, string ApiSecret, SecretMatcher? Matcher)? _secretCache;
    private (long SecretVer, string ApiSecret, Task<SecretMatcher?> Task, object Token)? _secretCacheRebuild;
    private int _secretMatcherBuildCountForTest;
    internal int SecretMatcherBuildCountForTest => Volatile.Read(ref _secretMatcherBuildCountForTest);
    internal Action? BeforeHarvestSecretsHookForTest { get; set; }
    internal Func<int, CancellationToken, Task<(bool Open, long Ms)>>? ProbePortOverrideForTest { get; set; }
    internal Func<string, CancellationToken, Task<DnsProbeItem>>? ProbeSystemDnsOverrideForTest { get; set; }
    internal Func<int, CancellationToken, Task<(string? Ip, long Ms, string? Error)>>? ProbeEgressIpOverrideForTest { get; set; }
    internal Func<string, CancellationToken, Task<IPAddress[]>>? ResolveHostAddressesOverrideForTest { get; set; }
    private readonly record struct FallbackDnsResult(
        List<string>? Addresses, List<uint>? V4, List<UInt128>? V6, bool FakeIpFiltered, string? DnsError);
    private volatile CompiledRuleIndex? _cachedRuleIndex;
    internal Func<bool>? IsCoreRunningOverride { get; set; }
    private bool IsCoreRunning => IsCoreRunningOverride?.Invoke() ?? core.IsRunning;

    [GeneratedRegex(@"\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", RegexOptions.IgnoreCase)]
    private static partial Regex UuidRegex();
    [GeneratedRegex(@"\b(authorization|password|passwd|secret|token|private[-_]?key|client[-_]?secret)\b(\s*[:=]\s*)([^\s,;""']+)",
        RegexOptions.IgnoreCase)]
    private static partial Regex InlineSecretKeyRegex();
    [GeneratedRegex(@"(?:https?|socks5?|ss|trojan|vmess|vless|hysteria2?|hy2|tuic|anytls|halo)://[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRedactRegex();

    private static NetworkDiagCheck Check(string id, string st, string det, long ms = 0) =>
        new() { Id = id, Status = st, Detail = det, DurationMs = ms };
    private static DnsProbeItem DnsItem(string id, string addr, string via, string st, Stopwatch sw, List<string>? ans = null,
        string? err = null) => new() {
            Id = id, Address = addr, Via = via, Status = st, Answers = ans ?? [],
            DurationMs = sw.ElapsedMilliseconds, Error = err
        };
    private static bool TryParsePort(ReadOnlySpan<char> s, out int port) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;
    private static int IpFamilyVer(IPAddress ip) => ip.AddressFamily == AddressFamily.InterNetworkV6 ? 6 : 4;
    private static async Task<T> RunTimedAsync<T>(
        int ms, CancellationToken ct, Func<CancellationToken, Stopwatch, Task<T>> run, Func<Exception, Stopwatch, T> onErr) {
        var sw = Stopwatch.StartNew();
        try { using var cts = TimeoutCts(ms, ct); return await CA(run(cts.Token, sw)); } catch (Exception ex) { return onErr(ex, sw); }
    }
    private static bool TrySplitHostPort(string s, out string host, out int port) {
        port = 0;
        if (s.StartsWith('[') && s.IndexOf(']') is > 1 and var cl)
            return (host = s[1..cl]) != null && cl + 2 < s.Length && s[cl + 1] == ':' && TryParsePort(s.AsSpan(cl + 2), out port);
        var c = s.IndexOf(':');
        if (c > 0 && s.LastIndexOf(':') == c && TryParsePort(s.AsSpan(c + 1), out port)) { host = s[..c].Trim('[', ']'); return true; }
        host = s.Trim('[', ']'); return false;
    }

    internal static bool IsFakeIpAddress(IPAddress ip) {
        Span<byte> b = stackalloc byte[16];
        if (!ip.TryWriteBytes(b, out var w)) return false;
        return ip.AddressFamily switch {
            AddressFamily.InterNetwork when w == 4 => (b[0] == 198 && b[1] is 18 or 19) || (b[0] == 100 && b[1] == 127),
            AddressFamily.InterNetworkV6 when w == 16 => b[0] == 0xFC && b[1] == 0x00 && (b[2] & 0xC0) == 0x00,
            _ => false
        };
    }

    private async Task<FallbackDnsResult> ResolveFallbackDnsAsync(string host, bool coreRunning, CancellationToken ct) {
        List<string> addrs = []; List<uint>? v4 = null; List<UInt128>? v6 = null;
        var fakeIpFiltered = false; string? dnsErr = null;
        void AddIp(IPAddress ip) {
            if (IsFakeIpAddress(ip)) { fakeIpFiltered = true; return; }
            var s = ip.ToString(); if (addrs.Contains(s, ScOrd)) return; addrs.Add(s);
            Span<byte> b = stackalloc byte[16]; if (!ip.TryWriteBytes(b, out var w)) return;
            if (w == 4) (v4 ??= []).Add(Bp.ReadUInt32BigEndian(b));
            else if (w == 16) (v6 ??= []).Add(Bp.ReadUInt128BigEndian(b));
        }
        try {
            using var cts = TimeoutCts(5000, ct);
            var resolved = ResolveHostAddressesOverrideForTest is { } dnsOv
                ? await CA(dnsOv(host, cts.Token))
                : await CA(Dns.GetHostAddressesAsync(host, cts.Token));
            foreach (var r in resolved) AddIp(r);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            dnsErr = ex.Message;
        }
        if (fakeIpFiltered && addrs.Count == 0 && coreRunning) {
            var dnsSnap = await CA(TryAsync(() => api.GetDnsRecordsAsync(ct)));
            ct.ThrowIfCancellationRequested();
            if (dnsSnap?.Records is { Count: > 0 } recs) {
                for (var i = recs.Count - 1; i >= 0; i--) {
                    if (!EqIc(recs[i].Domain.TrimEnd('.'), host.TrimEnd('.'))
                        || DnsRecordItem.ClassifySource(recs[i].Source) == "fake-ip") continue;
                    foreach (var ans in recs[i].Answers)
                        if (IPAddress.TryParse(ans, out var realIp) && !IsFakeIpAddress(realIp)) AddIp(realIp);
                    if (addrs.Count > 0) break;
                }
            }
        }
        return new(addrs, v4, v6, fakeIpFiltered, dnsErr);
    }

    public async Task<RouteInspectResult> InspectRouteAsync(
        string rawTarget, CancellationToken ct = default, string? network = null,
        string? processName = null, bool resolveDns = true) {
        ct.ThrowIfCancellationRequested();
        var (host, port, ipVer) = NormalizeTarget(rawTarget);
        var normNet = Blank(network) ? "tcp" : network.Trim().ToLowerInvariant();
        var normProc = Blank(processName) ? null : Path.GetFileName(processName.Trim());
        if (IsCoreRunning) {
            var kr = await CA(api.ExplainRouteAsync(new() {
                Host = host, DstIp = ipVer.HasValue ? host : null, Port = port,
                Network = normNet, ProcessName = normProc, ResolveDns = resolveDns && !ipVer.HasValue
            }, ct));
            if (kr != null && (HasText(kr.FinalOutbound) || HasText(kr.RuleType) || HasText(kr.MatchedRule))) {
                var kChain = kr.Chain is { Count: > 0 } ? kr.Chain.Where(HasText).ToList()
                    : HasText(kr.FinalOutbound) ? [kr.FinalOutbound!] : [ProxyGroup];
                var kFinal = HasText(kr.FinalOutbound) ? kr.FinalOutbound! : kChain[^1];
                if (!Eq(kChain[^1], kFinal)) kChain.Add(kFinal);
                var kIps = kr.ResolvedIps?.Where(HasText).Distinct(ScOrd).ToList() ?? [];
                var kSkipDns = ipVer.HasValue || !resolveDns;
                var (kDnsRes, kDnsDet, _) = kSkipDns ? ("", "", (string?)null)
                    : Ccb.DescribeEffectiveDnsForHost(store.GetSubscription(store.ActiveSubId), store.GetSettings(), host, kFinal);
                if (HasText(kr.DnsUpstream)) kDnsRes = kr.DnsUpstream!;
                return new() {
                    Input = rawTarget.Trim(), Host = host, Port = port, Addresses = kIps,
                    Source = "fletch-kernel", MatchedType = HasText(kr.RuleType) ? kr.RuleType!.ToUpperInvariant() : "MATCH",
                    MatchedPayload = kr.Payload ?? "", Chain = kChain, FinalOutbound = kFinal,
                    DnsResolver = kDnsRes, DnsDetour = kDnsDet, DnsSkipped = kSkipDns,
                    Confidence = HasText(kr.Confidence) ? kr.Confidence! : "exact"
                };
            }
        }
        ct.ThrowIfCancellationRequested();
        var (coreRunning, dnsSkipped) = (IsCoreRunning, ipVer.HasValue || !resolveDns);
        List<string> addrs = []; List<uint>? v4 = null; List<UInt128>? v6 = null;
        uint sV4 = 0; UInt128 sV6 = 0; bool hasV4 = false, hasV6 = false, fakeIpFiltered = false; string? dnsErr = null;
        if (ipVer.HasValue && IPAddress.TryParse(host, out var directIp)) {
            addrs.Add(directIp.ToString());
            Span<byte> b = stackalloc byte[16];
            if (directIp.TryWriteBytes(b, out var w)) {
                if (w == 4) (sV4, hasV4) = (Bp.ReadUInt32BigEndian(b), true);
                else if (w == 16) (sV6, hasV6) = (Bp.ReadUInt128BigEndian(b), true);
            }
        }
        FallbackDnsResult dnsResData = default;
        ClashConfigsResponse? cfgResp = null;
        List<ClashRuleItem>? fetchedRules = null;
        Dictionary<string, ClashProxyState>? allProxies = null;
        if (!dnsSkipped || coreRunning) {
            var dnsTask = !dnsSkipped
                ? ResolveFallbackDnsAsync(host, coreRunning, ct)
                : Task.FromResult(default(FallbackDnsResult));
            var configsTask = coreRunning
                ? TryAsync(() => api.GetConfigsAsync(4000, ct))
                : Task.FromResult<ClashConfigsResponse?>(null);
            var rulesTask = coreRunning
                ? TryAsync(() => api.GetLiveRulesAsync(ct))
                : Task.FromResult<List<ClashRuleItem>?>(null);
            var proxiesTask = coreRunning
                ? TryAsync(() => api.GetAllProxyStatesAsync(ct))
                : Task.FromResult<Dictionary<string, ClashProxyState>?>(null);
            await CA(Task.WhenAll(dnsTask, configsTask, rulesTask, proxiesTask));
            ct.ThrowIfCancellationRequested();
            dnsResData = dnsTask.Result;
            cfgResp = configsTask.Result;
            fetchedRules = rulesTask.Result;
            allProxies = proxiesTask.Result;
        }
        if (!dnsSkipped) {
            if (dnsResData.Addresses is { Count: > 0 }) addrs = dnsResData.Addresses;
            v4 = dnsResData.V4;
            v6 = dnsResData.V6;
            fakeIpFiltered = dnsResData.FakeIpFiltered;
            dnsErr = dnsResData.DnsError;
        }
        var live = coreRunning; AppSettings? settings = null;
        var mode = !live && dnsSkipped ? store.CurrentClashMode : (settings = store.GetSettings()).ClashMode;
        List<ClashRuleItem>? liveRules = null;
        if (live) {
            if (cfgResp?.Mode is { Length: > 0 } m) mode = m.ToLowerInvariant();
            if (fetchedRules is { Count: > 0 }) liveRules = fetchedRules;
            else live = false;
        }
        var unresolved = 0;
        var matched = mode switch {
            "direct" => new Hit(0, "MODE", "direct", "DIRECT"),
            "global" => new Hit(0, "MODE", "global", ProxyGroup),
            "block" => new Hit(0, "MODE", "block", "REJECT"),
            _ => new Hit(int.MaxValue, "MATCH", "", ProxyGroup)
        };
        if (mode is not ("direct" or "global" or "block")) {
            CompiledRuleIndex? idx = null;
            if (liveRules == null) {
                var (_, built) = await CA(buildCurrentConfig()); idx = _cachedRuleIndex;
                if (idx == null || !ReferenceEquals(idx.RulesRef, built.Rules)) _cachedRuleIndex = idx = CompiledRuleIndex.Build(built.Rules);
            }
            (Hit M, int U) EvalSync() {
                Span<uint> b4 = stackalloc uint[1]; b4[0] = sV4; Span<UInt128> b6 = stackalloc UInt128[1]; b6[0] = sV6;
                ReadOnlySpan<uint> tV4 = hasV4 ? b4 : CollectionsMarshal.AsSpan(v4);
                ReadOnlySpan<UInt128> tV6 = hasV6 ? b6 : CollectionsMarshal.AsSpan(v6);
                var hs = host.AsSpan();
                var ps = normProc.AsSpan();
                if (liveRules == null) return idx!.Evaluate(hs, ipVer.HasValue, port, ps, tV4, tV6);
                var unres = 0;
                foreach (var r in CollectionsMarshal.AsSpan(liveRules)) {
                    var ev = EvaluateSingleRule(r.Type, r.Payload, hs, port, ps, tV4, tV6);
                    if (ev == true) return (new(0, r.Type.ToUpperInvariant(), r.Payload, r.Proxy), unres);
                    if (ev == null) unres++;
                }
                return (matched, unres);
            }
            (matched, unresolved) = EvalSync();
        }
        List<string> chain = [matched.Target];
        if (coreRunning) {
            var all = allProxies;
            for (var hop = 0; hop < 8 && chain[^1] is not ("DIRECT" or "REJECT") and var cur; hop++) {
                var grp = all != null ? all.GetValueOrDefault(cur) : await CA(TryAsync(() => api.GetProxyGroupAsync(cur, ct)));
                ct.ThrowIfCancellationRequested();
                if (grp == null) break;
                if (grp.Type.Equals("Relay", StringComparison.OrdinalIgnoreCase) && grp.All is { Count: > 0 }) {
                    if (grp.All[^1].StartsWith(Ccb.InternalDialPrefix, StringComparison.Ordinal) && chain.Count > 1) chain.RemoveAt(chain.Count - 1);
                    foreach (var h in grp.All) {
                        var clean = Ccb.StripInternalDialPrefix(h);
                        if (chain.Count == 0 || chain[^1] != clean) chain.Add(clean);
                        if (h.StartsWith(Ccb.InternalDialPrefix, StringComparison.Ordinal)) continue;
                        for (var (subCur, subHop) = (h, 0); subHop < 3; subHop++) {
                            if (all?.GetValueOrDefault(subCur) is not { Now.Length: > 0 } sub || sub.Now == subCur) break;
                            if (chain[^1] != sub.Now) chain.Add(sub.Now); subCur = sub.Now;
                        }
                    }
                    break;
                }
                if (string.IsNullOrEmpty(grp.Now) || grp.Now == cur) break; chain.Add(grp.Now);
            }
        }
        var (dnsRes, dnsDet, _) = dnsSkipped ? ("", "", (string?)null) : Ccb.DescribeEffectiveDnsForHost(
            store.GetSubscription(store.ActiveSubId), settings ?? store.GetSettings(), host, chain[^1]);
        return new() {
            Input = rawTarget.Trim(), Host = host, Port = port, Addresses = addrs, DnsError = dnsErr,
            Source = live ? "live" : "generated", MatchedType = matched.Type, MatchedPayload = matched.Payload,
            Chain = chain, FinalOutbound = chain[^1], DnsResolver = dnsRes, DnsDetour = dnsDet, DnsSkipped = dnsSkipped,
            Confidence = unresolved == 0 && dnsErr == null ? "exact" : "estimated", FakeIpFiltered = fakeIpFiltered
        };
    }

    private sealed class CompiledRuleIndex(IReadOnlyList<string> rulesRef, Dictionary<string, Hit> exact,
        Dictionary<string, Hit> sfx, Dictionary<ulong, Hit> v4ByLen, ulong v4Mask, (UInt128 N, UInt128 M, Hit H)[] v6,
        (Hit H, bool DomOnly)[] fb, int firstCidrIdx) {
        public IReadOnlyList<string> RulesRef { get; } = rulesRef;
        public static CompiledRuleIndex Build(IReadOnlyList<string> rules) {
            Dictionary<string, Hit> ex = new(ScIc), sf = new(ScIc); Dictionary<ulong, Hit> c4 = []; ulong m4 = 0;
            List<(UInt128, UInt128, Hit)> c6 = []; List<(Hit, bool)> flb = []; var firstCidr = int.MaxValue;
            for (var i = 0; i < rules.Count; i++) {
                if (!ProxyProtocolCatalog.TrySplitClashRule(rules[i], out var t, out var p, out var target, out var extras)) {
                    var sp = rules[i].AsSpan().Trim();
                    if (sp.IndexOf(',') is > 0 and var c1
                        && EvaluateSingleRule(sp[..c1].Trim(), default, default, null, default, default, default) == null)
                        flb.Add((new(i, sp[..c1].Trim().ToString(), "", ""), false));
                    continue;
                }
                Hit h = new(i, t, t == "MATCH" ? "" : p, target);
                if (t == "DOMAIN") ex.TryAdd(p, h);
                else if (t == "DOMAIN-SUFFIX") { if (p.TrimStart('.', '+') is { Length: > 0 } k) sf.TryAdd(k, h); } else if (t is "IP-CIDR" or "IP-CIDR6" or "IPCIDR" or "IPCIDR6") {
                    if (HasSrcExtra(extras)) { flb.Add((new(i, "SRC-" + t, p, target), false)); continue; }
                    if (firstCidr == int.MaxValue) firstCidr = i;
                    if (TryParseCidrV4(p, out var n4, out _, out var pre4)) { m4 |= 1UL << pre4; c4.TryAdd(((ulong)pre4 << 32) | n4, h); } else if (TryParseCidrV6(p, out var n6, out var m6)) c6.Add((n6, m6, h));
                } else flb.Add((h, t is "DOMAIN-KEYWORD" or "DOMAINKEYWORD" or "DOMAIN-WILDCARD" or "DOMAINWILDCARD"));
            }
            return new(rules, ex, sf, c4, m4, [.. c6], [.. flb], firstCidr);
        }
        public (Hit Matched, int Unresolved) Evaluate(
            ReadOnlySpan<char> hostSpan, bool isIp, int? port, ReadOnlySpan<char> procSpan,
            ReadOnlySpan<uint> tV4, ReadOnlySpan<UInt128> tV6) {
            var best = new Hit(int.MaxValue, "MATCH", "", ProxyGroup);
            if (!isIp && !hostSpan.IsEmpty) {
                if (exact.Count > 0 && exact.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(hostSpan, out var eh)
                    && eh.Idx < best.Idx) best = eh;
                if (sfx.Count > 0) {
                    var lk = sfx.GetAlternateLookup<ReadOnlySpan<char>>();
                    for (var sub = hostSpan; !sub.IsEmpty;) {
                        if (lk.TryGetValue(sub, out var sh) && sh.Idx < best.Idx) best = sh;
                        var dot = sub.IndexOf('.'); if (dot < 0 || dot == sub.Length - 1) break; sub = sub[(dot + 1)..];
                    }
                }
            }
            if (!tV4.IsEmpty && v4Mask != 0)
                foreach (var ip in tV4)
                    for (var bits = v4Mask; bits != 0; bits &= bits - 1) {
                        var pre = BitOperations.TrailingZeroCount(bits);
                        var net = pre == 0 ? 0u : ip & (uint.MaxValue << (32 - pre));
                        if (v4ByLen.TryGetValue(((ulong)pre << 32) | net, out var h4) && h4.Idx < best.Idx) best = h4;
                    }
            for (var i = 0; !tV6.IsEmpty && i < v6.Length && v6[i].H.Idx < best.Idx; i++)
                foreach (var ip in tV6) if ((ip & v6[i].M) == v6[i].N) { best = v6[i].H; break; }
            var unresolved = 0;
            for (var i = 0; i < fb.Length && fb[i].H.Idx < best.Idx; i++) {
                ref readonly var f = ref fb[i]; if (isIp && f.DomOnly) continue;
                var ev = EvaluateSingleRule(f.H.Type, f.H.Payload, hostSpan, port, procSpan, tV4, tV6);
                if (ev == true) { best = f.H; break; }
                if (ev == null) unresolved++;
            }
            if (tV4.IsEmpty && tV6.IsEmpty && firstCidrIdx < best.Idx) unresolved++;
            return (best, unresolved);
        }
    }

    private static bool? EvaluateSingleRule(ReadOnlySpan<char> type, ReadOnlySpan<char> payload,
        ReadOnlySpan<char> host, int? port, ReadOnlySpan<char> procSpan, ReadOnlySpan<uint> tV4, ReadOnlySpan<UInt128> tV6) {
        static bool Is(ReadOnlySpan<char> s, string lit) => s.Equals(lit, IC);
        if (Is(type, "MATCH") || Is(type, "FINAL")) return true;
        if (Is(type, "DOMAIN")) return host.Equals(payload, IC);
        if (Is(type, "DOMAIN-SUFFIX") || Is(type, "DOMAINSUFFIX"))
            return payload.TrimStart(".+") is var s && (host.Equals(s, IC)
                || (host.Length > s.Length && host[host.Length - s.Length - 1] == '.' && host[^s.Length..].Equals(s, IC)));
        if (Is(type, "DOMAIN-KEYWORD") || Is(type, "DOMAINKEYWORD")) return host.Contains(payload, IC);
        if (Is(type, "DOMAIN-WILDCARD") || Is(type, "DOMAINWILDCARD")) return Ccb.WildcardMatch(payload.ToString(), host.ToString());
        if (Is(type, "DST-PORT") || Is(type, "DSTPORT")) return port.HasValue ? MatchesPortSpec(payload, port.Value) : null;
        if (Is(type, "PROCESS-NAME") || Is(type, "PROCESSNAME")) return procSpan.IsEmpty ? null : procSpan.Equals(payload, IC);
        if (Is(type, "PROCESS-PATH") || Is(type, "PROCESSPATH"))
            return procSpan.IsEmpty ? null : procSpan.Equals(Path.GetFileName(payload), IC);
        if (Is(type, "IP-CIDR") || Is(type, "IPCIDR") || Is(type, "IP-CIDR6") || Is(type, "IPCIDR6"))
            return HasSrcOption(payload) || (tV4.IsEmpty && tV6.IsEmpty) ? null : MatchesCidr(payload, tV4, tV6);
        return IsRuleTypeToken(type) ? null : false;
    }
    private static bool HasSrcExtra(string[] extras) {
        for (var i = 0; i < extras.Length; i++) if (EqIc(extras[i], "src")) return true;
        return false;
    }
    private static bool HasSrcOption(ReadOnlySpan<char> payload) {
        var ci = payload.IndexOf(',');
        if (ci < 0) return false;
        var rest = payload[(ci + 1)..];
        while (!rest.IsEmpty) {
            var next = rest.IndexOf(',');
            var tok = (next >= 0 ? rest[..next] : rest).Trim();
            if (tok.Equals("src", IC)) return true;
            if (next < 0) break;
            rest = rest[(next + 1)..];
        }
        return false;
    }
    private static bool IsRuleTypeToken(ReadOnlySpan<char> s) {
        if (s.IsEmpty || !char.IsAsciiLetter(s[0])) return false;
        for (var i = 1; i < s.Length; i++) if (!char.IsAsciiLetterOrDigit(s[i]) && s[i] is not ('-' or '_')) return false;
        return true;
    }
    private static bool MatchesCidr(ReadOnlySpan<char> p, ReadOnlySpan<uint> v4, ReadOnlySpan<UInt128> v6) {
        if (!p.Contains(':')) {
            if (!v4.IsEmpty && TryParseCidrV4(p, out var n, out var m, out _)) foreach (var a in v4) if ((a & m) == n) return true;
        } else if (!v6.IsEmpty && TryParseCidrV6(p, out var n6, out var m6))
            foreach (var a in v6) if ((a & m6) == n6) return true;
        return false;
    }
    private static bool TryParseCidrBytes(ReadOnlySpan<char> p, bool v6, Span<byte> buf, out int pre) {
        pre = 0; if (p.Contains(':') != v6) return false;
        var c = (p.IndexOf(',') is >= 0 and var ci ? p[..ci] : p).Trim(); var sl = c.IndexOf('/');
        if (sl <= 0 || sl >= c.Length - 1 || !int.TryParse(c[(sl + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out pre)
            || pre < 0 || pre > (v6 ? 128 : 32)) return false;
        var ipSpan = c[..sl]; var fam = v6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        return (v6 || ipSpan.Count('.') == 3) && IPAddress.TryParse(ipSpan, out var ip)
            && ip.AddressFamily == fam && ip.TryWriteBytes(buf, out var w) && w == buf.Length;
    }
    private static bool TryParseCidrV4(ReadOnlySpan<char> p, out uint net, out uint mask, out int pre) {
        net = mask = 0; Span<byte> b = stackalloc byte[4]; if (!TryParseCidrBytes(p, false, b, out pre)) return false;
        mask = pre == 0 ? 0u : uint.MaxValue << (32 - pre); net = Bp.ReadUInt32BigEndian(b) & mask; return true;
    }
    private static bool TryParseCidrV6(ReadOnlySpan<char> p, out UInt128 net, out UInt128 mask) {
        net = mask = UInt128.Zero; Span<byte> b = stackalloc byte[16]; if (!TryParseCidrBytes(p, true, b, out var pre)) return false;
        mask = pre == 0 ? UInt128.Zero : UInt128.MaxValue << (128 - pre); net = Bp.ReadUInt128BigEndian(b) & mask; return true;
    }
    internal static bool MatchesPortSpec(string payload, int port) => HasText(payload) && MatchesPortSpec(payload.AsSpan(), port);
    private static bool MatchesPortSpec(ReadOnlySpan<char> p, int port) {
        if (p.IsEmpty || port is < 1 or > 65535) return false;
        while (!p.IsEmpty) {
            var sep = p.IndexOfAny('/', ','); var part = (sep >= 0 ? p[..sep] : p).Trim();
            p = sep >= 0 ? p[(sep + 1)..] : default; if (part.IsEmpty) continue;
            var d = part.IndexOf('-');
            if (d > 0 && d < part.Length - 1
                ? TryParsePort(part[..d], out var a) && TryParsePort(part[(d + 1)..], out var b) && a <= b && port >= a && port <= b
                : TryParsePort(part, out var eq) && eq == port) return true;
        }
        return false;
    }
    internal static (string Host, int? Port, int? IpVersion) NormalizeTarget(string raw) {
        if (Blank(raw)) throw new ArgumentException("Please enter a domain, IP address, or URL."); var s = raw.Trim();
        static int? IpVer(string h) => IPAddress.TryParse(h, out var ip) ? IpFamilyVer(ip) : null;
        if (s.Contains("://", Ord)) {
            if (!Uri.TryCreate(s, UriKind.Absolute, out var u)) throw new ArgumentException("Invalid URL.");
            var h = u.Host.Trim('[', ']'); return (h, u.Port > 0 ? u.Port : null, IpVer(h));
        }
        if (IPAddress.TryParse(s, out var ip0)) return (ip0.ToString(), null, IpFamilyVer(ip0));
        if (s.IndexOfAny(['/', '?', '#']) is >= 0 and var pi) s = s[..pi].Trim();
        if (s.Length == 0) throw new ArgumentException("Please enter a domain, IP address, or URL.");
        if (TrySplitHostPort(s, out var hpHost, out var hpPort)) return (hpHost, hpPort, IpVer(hpHost));
        return IPAddress.TryParse(hpHost, out var ip1) ? (ip1.ToString(), null, IpFamilyVer(ip1)) : (s, null, null);
    }
    public async Task<List<PortInspectItem>> InspectPortsAsync(string rawPorts, CancellationToken ct = default) {
        var ports = (rawPorts ?? "").Split([',', ' ', ';', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static tok => TryParsePort(tok, out var pt) ? pt : throw new ArgumentException($"Invalid port number: {tok}"))
            .Distinct().ToList();
        if (ports.Count is < 1 or > 20) throw new ArgumentException("Specify between 1 and 20 ports.");
        var (s, running, corePid) = (store.GetSettings(), core.IsRunning, core.ProcessId);
        var listeners = Win32Native.QueryTcpListenersByPort();
        return [.. await CA(Task.WhenAll(ports.Select(async port => {
            var sw = Stopwatch.StartNew(); var hasL = listeners.TryGetValue(port, out var pid);
            var open = hasL && await CA(CoreManager.IsPortOpenAsync(port, 500, ct)); sw.Stop();
            var role = port == s.MixedPort ? "mixed" : port == s.ClashApiPort ? "clash-api" : "custom";
            var expected = running && role != "custom";
            var owner = hasL ? Try(() => { using var p = Process.GetProcessById(pid); return p.ProcessName; }, $"PID {pid}") : null;
            var conflict = open && !(hasL && corePid == pid) && (expected || role != "custom");
            var st = conflict || (expected && !open) ? "fail" : open && !expected ? "warn" : "pass";
            return new PortInspectItem { Port = port, Role = role, Listening = open, OwnerPid = hasL ? pid : null,
                OwnerName = owner, DurationMs = sw.ElapsedMilliseconds, Status = st };
        })))];
    }
    public async Task<DnsCompareResult> CompareDnsAsync(string rawHost, CancellationToken ct = default) {
        var (host, _, ipVer) = NormalizeTarget(rawHost);
        if (ipVer.HasValue) throw new ArgumentException("Enter a domain name rather than an IP literal.");
        var (s, sub) = (store.GetSettings(), store.GetSubscription(store.ActiveSubId));
        var proxyPort = core.IsRunning ? s.MixedPort : 0;
        static string StripTag(string x) => x.Split('#', 2)[0].Trim();
        string? PickPriv(string h) => Ccb.DescribeEffectiveDnsForHost(sub, s, h, "DIRECT").ProfilePrivateServer is { Length: > 0 } p
            && StripTag(p) is var b && !EqIc(b, "system") && !b.StartsWith("dhcp://", IC)
            && !EqIc(b, StripTag(s.DnsLocal)) && !EqIc(b, StripTag(s.DnsRemote)) ? p : null;
        int PortFor(string spec) => Ccb.IsProxyDetouredDnsServer(spec) ? proxyPort : 0;
        var (sysT, locT, remT) = (ProbeSystemDnsAsync(host, ct), ProbeWireDnsAsync("local", s.DnsLocal, host, 0, ct),
            ProbeWireDnsAsync("remote", s.DnsRemote, host, proxyPort, ct));
        var profT = PickPriv(host) is { } sp ? ProbeWireDnsAsync("profile", sp, host, PortFor(sp), ct) : null;
        await CA(Task.WhenAll(profT != null ? [sysT, locT, remT, profT] : new Task[] { sysT, locT, remT }));
        List<DnsProbeItem> results = [sysT.Result, locT.Result.Item, remT.Result.Item];
        if (profT != null) results.Add(profT.Result.Item);
        else if ((locT.Result.Cname ?? remT.Result.Cname) is { Length: > 0 } cn && PickPriv(cn) is { } cp)
            results.Add((await CA(ProbeWireDnsAsync("profile", cp, cn, PortFor(cp), ct))).Item);
        var (status, code, _) = AssessDnsAnomalies(results);
        return new() { Host = host, Results = results, AssessmentStatus = status, AssessmentResult = code };
    }
    private static Task<DnsProbeItem> ProbeSystemDnsAsync(string host, CancellationToken ct) =>
        RunTimedAsync(6000, ct, async (t, sw) => DnsItem("system", "System DNS", "system", "pass", sw,
            [.. (await CA(Dns.GetHostAddressesAsync(host, t))).Select(static a => a.ToString()).Distinct(ScOrd)]),
            static (ex, sw) => DnsItem("system", "System DNS", "system", "fail", sw, err: ex.Message));
    private static Task<(DnsProbeItem Item, string? Cname)> ProbeWireDnsAsync(
        string id, string serverSpec, string domain, int proxyPort, CancellationToken ct) =>
        RunTimedAsync<(DnsProbeItem, string?)>(7000, ct, async (t, sw) => {
            async Task<(byte[]? D, Exception? E)> Send(ushort qt) {
                try { return (await CA(SendDnsWireAsync(serverSpec, BuildDnsWireQuery(domain, qt), proxyPort, t)), null); } catch (Exception ex) { return (null, ex); }
            }
            var (t1, t2) = (Send(1), Send(28)); await CA(Task.WhenAll(t1, t2)); var ((rA, eA), (r4A, e4A)) = (t1.Result, t2.Result);
            if (rA == null && r4A == null) throw eA ?? e4A ?? new IOException("DNS query failed.");
            List<string> ans = [];
            var cnA = rA != null ? ParseDnsWireResponse(rA, domain, ans) : null;
            var cn4A = r4A != null ? ParseDnsWireResponse(r4A, domain, ans) : null;
            var cn = cnA ?? cn4A;
            var rc = ExtractRcode(rA) is > 0 and var a ? a : ExtractRcode(r4A);
            var err = ans.Count > 0 ? null : rc != 0 ? $"DNS server returned {FormatRcode(rc)}." : "No A/AAAA records returned.";
            return (DnsItem(id, serverSpec, proxyPort > 0 ? "proxy" : "direct", ans.Count > 0 ? "pass" : "fail", sw, ans, err), cn);
        }, (ex, sw) => (DnsItem(id, serverSpec, proxyPort > 0 ? "proxy" : "direct", "fail", sw, err: ex.Message), null));

    internal static async Task<byte[]> SendDnsWireAsync(string serverSpec, byte[] wireQuery, int proxyPort, CancellationToken ct) {
        var spec = (serverSpec.IndexOf('#') is >= 0 and var hi ? serverSpec[..hi] : serverSpec).Trim();
        if (Blank(spec)) throw new ArgumentException("DNS server specification is empty.");
        if (spec.StartsWith("https://", IC) || spec.StartsWith("h3://", IC) || spec.StartsWith("http3://", IC)) {
            var https = "https://" + spec[(spec.IndexOf("://", Ord) + 3)..];
            var b64 = System.Buffers.Text.Base64Url.EncodeToString(wireQuery);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{https}{(https.Contains('?') ? '&' : '?')}dns={b64}");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));
            using var resp = await CA(UpdateService.GetHttpClient(proxyPort, false).SendAsync(req, ct));
            resp.EnsureSuccessStatusCode(); return ValidateDnsResp(wireQuery, await CA(resp.Content.ReadAsByteArrayAsync(ct)));
        }
        string host; int port; bool useTls = false, useUdp;
        if (spec.Contains("://", Ord)) {
            var u = new Uri(spec);
            if (EqIc(u.Scheme, "quic")) throw new NotSupportedException("DNS-over-QUIC (quic://) direct probe is not supported.");
            (host, useTls, useUdp) = (u.Host.Trim('[', ']'), EqIc(u.Scheme, "tls"), EqIc(u.Scheme, "udp") && proxyPort <= 0);
            port = u.Port > 0 ? u.Port : useTls ? 853 : 53;
        } else { ParseBareDnsHostPort(spec, out host, out port); useUdp = proxyPort <= 0; }
        if (useUdp) {
            if (!IPAddress.TryParse(host, out var ip))
                ip = (await CA(Dns.GetHostAddressesAsync(host, ct))) is { Length: > 0 } a
                    ? a.FirstOrDefault(static x => x.AddressFamily == AddressFamily.InterNetwork) ?? a[0]
                    : throw new IOException($"Could not resolve DNS server host: {host}");
            using var udp = new UdpClient(ip.AddressFamily); await CA(udp.SendAsync(wireQuery, new IPEndPoint(ip, port), ct));
            var buf = ValidateDnsResp(wireQuery, (await CA(udp.ReceiveAsync(ct))).Buffer);
            if ((buf[2] & 0x02) == 0) return buf;
        }
        using var tcp = new TcpClient();
        if (proxyPort > 0) {
            await CA(tcp.ConnectAsync("127.0.0.1", proxyPort, ct));
            var (ns, ch) = (tcp.GetStream(), host.Contains(':') ? $"[{host}]" : host);
            await CA(ns.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {ch}:{port} HTTP/1.1\r\nHost: {ch}:{port}\r\n\r\n"), ct));
            if (await CA(ReadConnectStatusLineAsync(ns, ct)) is var st && !IsHttp200StatusLine(st))
                throw new IOException($"Proxy CONNECT failed: {st}");
        } else await CA(tcp.ConnectAsync(host, port, ct));
        Stream tr = tcp.GetStream();
        try {
            if (useTls) {
                var ssl = new SslStream(tr, false); tr = ssl;
                await CA(ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, ct));
            }
            var framed = new byte[wireQuery.Length + 2]; Bp.WriteUInt16BigEndian(framed, (ushort)wireQuery.Length);
            Buffer.BlockCopy(wireQuery, 0, framed, 2, wireQuery.Length); await CA(tr.WriteAsync(framed, ct));
            var lb = new byte[2]; await CA(tr.ReadExactlyAsync(lb, ct));
            var resp = new byte[Bp.ReadUInt16BigEndian(lb)]; await CA(tr.ReadExactlyAsync(resp, ct));
            return ValidateDnsResp(wireQuery, resp);
        } finally { await CA(tr.DisposeAsync()); }
    }
    private static byte[] ValidateDnsResp(ReadOnlySpan<byte> q, byte[] r) {
        if (r.Length < 12) throw new IOException("DNS response packet is truncated (< 12 bytes).");
        if ((r[2] & 0x80) == 0) throw new IOException("DNS packet is not a response (QR=0).");
        if (q.Length >= 2 && (r[0] != q[0] || r[1] != q[1])) throw new IOException("DNS response transaction ID mismatch.");
        return r;
    }
    private static int ExtractRcode(byte[]? m) => m is { Length: >= 12 } && (m[2] & 0x80) != 0 ? m[3] & 0x0F : 0;
    private static string FormatRcode(int r) =>
        r switch { 1 => "FORMERR", 2 => "SERVFAIL", 3 => "NXDOMAIN", 4 => "NOTIMP", 5 => "REFUSED", _ => $"RCODE {r}" };
    private static byte[] BuildDnsWireQuery(string domain, ushort qtype) {
        var ascii = new IdnMapping().GetAscii(domain.Trim().TrimEnd('.')); var (buf, off) = (new byte[12 + ascii.Length + 6], 12);
        Bp.WriteUInt16BigEndian(buf, (ushort)RandomNumberGenerator.GetInt32(1, 65535)); (buf[2], buf[5]) = (1, 1);
        foreach (var lbl in ascii.Split('.')) {
            if (lbl.Length is 0 or > 63) throw new ArgumentException($"Invalid DNS label in domain: {domain}");
            buf[off++] = (byte)lbl.Length; Encoding.ASCII.GetBytes(lbl, buf.AsSpan(off, lbl.Length)); off += lbl.Length;
        }
        Bp.WriteUInt16BigEndian(buf.AsSpan(off + 1, 2), qtype); buf[off + 4] = 1; return buf;
    }
    private static string? ParseDnsWireResponse(ReadOnlySpan<byte> msg, string queryHost, List<string> answers) {
        if (msg.Length < 12 || (msg[2] & 0x80) == 0) return null;
        var collect = (msg[3] & 0x0F) == 0;
        int qd = Bp.ReadUInt16BigEndian(msg[4..6]), an = Bp.ReadUInt16BigEndian(msg[6..8]), off = 12;
        for (var q = 0; q < qd; q++) { if (!TryScanDnsName(msg, ref off, null) || off + 4 > msg.Length) return null; off += 4; }
        var sb = new StringBuilder(64); List<(string Owner, string Target)>? cnames = null;
        for (var a = 0; a < an; a++) {
            sb.Clear(); if (!TryScanDnsName(msg, ref off, sb) || off + 10 > msg.Length) break;
            ushort rt = Bp.ReadUInt16BigEndian(msg.Slice(off, 2)), rl = Bp.ReadUInt16BigEndian(msg.Slice(off + 8, 2));
            off += 10; if (off + rl > msg.Length) break;
            if (collect && ((rt == 1 && rl == 4) || (rt == 28 && rl == 16))) {
                if (new IPAddress(msg.Slice(off, rl)).ToString() is var ip && !answers.Contains(ip, ScOrd)) answers.Add(ip);
            } else if (rt == 5) {
                var (owner, ro) = (sb.ToString(), off); sb.Clear();
                if (TryScanDnsName(msg, ref ro, sb) && sb.Length > 0) (cnames ??= []).Add((owner, sb.ToString()));
            }
            off += rl;
        }
        if (cnames == null) return null;
        var cur = queryHost.Trim().TrimEnd('.').ToLowerInvariant(); var seen = new HashSet<string>(ScIc) { cur };
        for (var hop = 0; hop < 8; hop++)
            if (cnames.FirstOrDefault(c => EqIc(c.Owner, cur) && !seen.Contains(c.Target)).Target is { Length: > 0 } nx) seen.Add(cur = nx);
            else break;
        return seen.Count > 1 ? cur : null;
    }
    private static bool TryScanDnsName(ReadOnlySpan<byte> msg, ref int offset, StringBuilder? sb) {
        for (int pos = offset, endOff = -1, jumps = 0; pos < msg.Length && jumps++ < 64;) {
            var len = msg[pos];
            if (len == 0) { offset = endOff < 0 ? pos + 1 : endOff; return true; }
            if ((len & 0xC0) == 0xC0) {
                if (pos + 1 >= msg.Length) return false;
                if (sb == null) { offset = pos + 2; return true; }
                if ((((len & 0x3F) << 8) | msg[pos + 1]) is var ptr && ptr >= msg.Length) return false;
                if (endOff < 0) endOff = pos + 2; pos = ptr; continue;
            }
            if ((len & 0xC0) != 0 || pos + 1 + len > msg.Length) return false;
            if (sb != null) {
                if (sb.Length > 0) sb.Append('.');
                for (var i = 0; i < len; i++) sb.Append(char.ToLowerInvariant((char)msg[pos + 1 + i]));
            }
            pos += 1 + len;
        }
        return false;
    }
    private static async Task<string> ReadConnectStatusLineAsync(Stream s, CancellationToken ct) {
        List<byte> buf = new(256); var one = new byte[1];
        while (buf.Count < 16_384) {
            if (await CA(s.ReadAsync(one, ct)) == 0) throw new IOException("Proxy closed connection during CONNECT.");
            buf.Add(one[0]);
            if (buf.Count >= 4 && CollectionsMarshal.AsSpan(buf)[^4..].SequenceEqual("\r\n\r\n"u8)) {
                var txt = Encoding.ASCII.GetString(CollectionsMarshal.AsSpan(buf));
                return txt.IndexOf("\r\n", Ord) is >= 0 and var crlf ? txt[..crlf] : txt;
            }
        }
        throw new IOException("Proxy CONNECT response headers exceeded 16 KB.");
    }
    internal static bool IsHttp200StatusLine(string statusLine) {
        int sp; if (Blank(statusLine) || !statusLine.StartsWith("HTTP/", IC) || (sp = statusLine.IndexOf(' ')) < 0) return false;
        var rest = statusLine.AsSpan(sp + 1).TrimStart();
        return rest.Length >= 3 && rest.StartsWith("200", Ord) && (rest.Length == 3 || rest[3] is ' ' or '\t');
    }
    internal static (string Status, string Code, List<string> Values) AssessDnsAnomalies(List<DnsProbeItem> items) {
        List<string> susp = [.. items.Where(static it => it.Status == "pass" && !IsTunFakeItem(it))
            .SelectMany(static it => it.Answers.Where(a => IPAddress.TryParse(a, out var ip) && IsPrivateIp(ip)
                && !(EqIc(it.Id, "system") && IsTunFakeIp(ip))).Select(a => $"{it.Id}:{a}"))];
        if (susp.Count > 0) return ("warn", "suspicious-private", susp);
        var passed = items.Where(static x => x.Status == "pass" && x.Answers.Count > 0 && !IsTunFakeItem(x)).ToList();
        if (passed.Count < 2) return ("skip", "inconclusive", []);
        var rem = passed.FirstOrDefault(static x => x.Id == "remote") ?? passed[^1]; var remSet = rem.Answers.ToHashSet(ScIc);
        var div = passed.Where(x => x.Id != rem.Id && !x.Answers.Any(remSet.Contains)).Select(static x => x.Id).ToList();
        return div.Count > 0 ? ("warn", "divergent", div) : ("pass", "no-anomaly", []);
    }
    private static bool IsTunFakeItem(DnsProbeItem it) => EqIc(it.Id, "system") && it.Answers.Count > 0
        && it.Answers.All(static a => IPAddress.TryParse(a, out var ip) && IsTunFakeIp(ip));
    internal static bool IsTunFakeIp(IPAddress ip) => IsFakeIpAddress(ip);
    private static bool IsPrivateIp(IPAddress ip) {
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.IsIPv6LinkLocal) return true;
        Span<byte> b = stackalloc byte[16];
        return ip.TryWriteBytes(b, out _) && (ip.AddressFamily == AddressFamily.InterNetwork
            ? b[0] is 0 or 10 or 127 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254) || b[0] >= 224 : (b[0] & 0xFE) == 0xFC);
    }
    internal static (string Status, string Detail) EvaluateGeodataBackendCheck(
        bool running, FletchInfoResponse? fi, string fletchGeoDataPath) {
        if (running && fi != null) {
            if (EqIc(fi.GeodataBackend, "fgd-mmap") || EqIc(fi.GeodataBackend, "fgd-mem"))
                return ("pass", $"Fast Rule Index ({fi.FgdGeositeCategories} GeoSite / {fi.FgdGeoipCategories} GeoIP)");
            if (string.IsNullOrWhiteSpace(fi.GeodataBackend) || EqIc(fi.GeodataBackend, "none")) {
                var detail = fi.GeodataDegraded && (fi.GeodataDegradedRules > 0 || fi.GeodataDegradedDnsPolicies > 0)
                    ? $"none — geodata missing ({fi.GeodataDegradedRules} rules, {fi.GeodataDegradedDnsPolicies} DNS filters inactive; update fletch.fgd)"
                    : "none — geodata missing (GEOSITE/GEOIP/DNS rules inactive; update fletch.fgd)";
                return ("fail", detail);
            }
            return ("warn", $"{fi.GeodataBackend} (standard mode; update fletch.fgd for fast rule index)");
        }
        return Fu.TryReadFletchGeoHeader(fletchGeoDataPath, out var gs, out var gi, out _)
            ? ("pass", $"fletch.fgd ready ({gs} GeoSite / {gi} GeoIP)")
            : ("warn", "fletch.fgd missing");
    }
    public async Task<NetworkDiagResult> RunNetworkDiagnosticsAsync(bool systemProxyEnabled, CancellationToken ct = default) =>
        (await CA(RunNetworkDiagnosticsCoreAsync(systemProxyEnabled, ct))).Result;

    private async Task<(NetworkDiagResult Result, FletchInfoResponse? FletchInfo)> RunNetworkDiagnosticsCoreAsync(
        bool systemProxyEnabled, CancellationToken ct = default) {
        var (s, bin, running) = (store.GetSettings(), core.ResolveBinaryPath(), core.IsRunning);
        Task<(bool Open, long Ms)> Port(int p) => ProbePortOverrideForTest is { } portOv
            ? portOv(p, ct)
            : RunTimedAsync(1000, ct,
                async (t, sw) => (await CA(CoreManager.IsPortOpenAsync(p, 800, t)), sw.ElapsedMilliseconds),
                static (_, sw) => (false, sw.ElapsedMilliseconds));
        Task<(string? Ip, long Ms, string? Error)> Egress(int p) =>
            ProbeEgressIpOverrideForTest is { } ov ? ov(p, ct) : ProbeEgressIpAsync(p, ct);
        var apiT = !running
            ? Task.FromResult<(NetworkDiagCheck, FletchInfoResponse?)>((Check("clashApi", "skip", "Fletch stopped"), null))
            : RunTimedAsync<(NetworkDiagCheck, FletchInfoResponse?)>(6000, ct, async (t, sw) => {
                var verTask = api.GetVersionAsync(t);
                var fiTask = TryAsync(() => api.GetFletchInfoAsync(t));
                await CA(Task.WhenAll(verTask, fiTask));
                var (ver, fi) = (verTask.Result, fiTask.Result);
                var v = fi?.Version ?? ver?.Version;
                return (Check("clashApi", "pass", fi != null ? $"Fletch v{v ?? "0.1.0"}"
                    : v != null ? $"Fletch v{v}" : "Fletch Authenticated", sw.ElapsedMilliseconds), fi);
            }, static (ex, sw) => (Check("clashApi", "fail", ex.Message, sw.ElapsedMilliseconds), null));
        var dnsT = ProbeSystemDnsOverrideForTest is { } dnsOv
            ? dnsOv("www.gstatic.com", ct)
            : ProbeSystemDnsAsync("www.gstatic.com", ct);
        var (mT, aT, dIpT) = (Port(s.MixedPort), Port(s.ClashApiPort), Egress(0));
        var pIpT = running ? Egress(s.MixedPort) : Task.FromResult<(string?, long, string?)>((null, 0L, null));
        await CA(Task.WhenAll(mT, aT, apiT, dnsT, dIpT, pIpT));
        var ((mOpen, mMs), (aOpen, aMs), (apiChk, fi)) = (mT.Result, aT.Result, apiT.Result);
        var (dns, (dIp, dMs, dErr), (pIp, pMs, pErr)) = (dnsT.Result, dIpT.Result, pIpT.Result);
        string Ps(bool o) => running ? (o ? "pass" : "fail") : (o ? "warn" : "skip");
        var regOn = SystemProxyService.IsProxyActiveFor(s.MixedPort);
        var hasTun = s.EnableTun && TunAdapterService.HasActiveTunInterface();
        var (geoSt, geoDet) = EvaluateGeodataBackendCheck(running, fi, core.FletchGeoDataPath);
        var sameIp = dIp != null && pIp != null && EqIc(dIp, pIp);
        var egressChk = !running ? Check("egressCompare", "skip", "Core stopped")
            : dIp == null || pIp == null ? Check("egressCompare", "skip", "Incomplete egress IP data")
            : Check("egressCompare", sameIp && !hasTun ? "warn" : "pass", $"{dIp} → {pIp}{(sameIp && hasTun ? " (TUN)" : "")}");
        var dnsDet = dns.Status == "pass" ? string.Join(", ", dns.Answers.Take(3)) : dns.Error ?? "Failed";
        List<NetworkDiagCheck> checks = [
            Check("coreInstalled", bin != null ? "pass" : "fail", bin != null ? $"Fletch ({bin})" : "Fletch binary missing"),
            Check("coreRunning", running ? "pass" : "warn", running ? $"Fletch PID {core.ProcessId}" : "Fletch stopped"),
            Check("mixedPort", Ps(mOpen), $"127.0.0.1:{s.MixedPort} ({(mOpen ? "open" : "closed")})", mMs),
            Check("apiPort", Ps(aOpen), $"127.0.0.1:{s.ClashApiPort} ({(aOpen ? "open" : "closed")})", aMs),
            apiChk, Check("geodataBackend", geoSt, geoDet),
            Check("systemProxy", systemProxyEnabled == regOn ? "pass" : "warn", regOn ? $"127.0.0.1:{s.MixedPort}" : "Disabled"),
            !s.EnableTun ? Check("tun", "skip", "TUN disabled")
                : Check("tun", hasTun ? "pass" : "fail", hasTun ? "Adapter active" : "Adapter not detected"),
            Check("dns", dns.Status, dnsDet, dns.DurationMs),
            Check("directIp", dIp != null ? "pass" : "warn", dIp ?? dErr ?? "Unavailable", dMs),
            running ? Check("proxyIp", pIp != null ? "pass" : "fail", pIp ?? pErr ?? "Unavailable", pMs)
                : Check("proxyIp", "skip", "Core stopped"), egressChk
        ];
        int Cnt(string st) => checks.Count(c => c.Status == st);
        return (new() {
            GeneratedAt = DateTimeOffset.UtcNow.ToString("O"), Checks = checks,
            PassCount = Cnt("pass"), WarnCount = Cnt("warn"), FailCount = Cnt("fail"), SkipCount = Cnt("skip")
        }, fi);
    }
    private static Task<(string? Ip, long Ms, string? Error)> ProbeEgressIpAsync(int proxyPort, CancellationToken ct) =>
        RunTimedAsync<(string?, long, string?)>(8000, ct, async (t, sw) => {
            var json = await CA(UpdateService.GetHttpClient(proxyPort, false).GetStringAsync("https://api.ipify.org?format=json", t));
            return (JsonSerializer.Deserialize(json, Jc.Default.IpifyResponseDto)?.Ip, sw.ElapsedMilliseconds, null);
        }, static (ex, sw) => (null, sw.ElapsedMilliseconds, ex.Message));
    public async Task<string> ExportDiagnosticBundleAsync(string destinationPath, bool systemProxyOn, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        var matcherTask = GetCachedSecretMatcherAsync(ct);
        var diagTask = Task.Run(() => RunNetworkDiagnosticsCoreAsync(systemProxyOn, ct), ct);
        var verTask = Task.Run(() => core.GetCoreVersionAsync(ct), ct);
        await CA(Task.WhenAll(matcherTask, diagTask, verTask));
        ct.ThrowIfCancellationRequested();
        var (matcher, (diag, fi), ver) = (matcherTask.Result, diagTask.Result, verTask.Result);
        var (s, sub) = (store.GetSettings(), store.GetSubscriptionMetadata(store.ActiveSubId));
        foreach (var ch in diag.Checks) ch.Detail = RedactWithMatcher(ch.Detail, matcher);
        var logs = core.GetRecentLogs();
        var redLogs = new string[logs.Count];
        for (var i = 0; i < logs.Count; i++) redLogs[i] = RedactWithMatcher(logs[i].Line, matcher);
        using var ms = new MemoryStream();
        await using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true })) {
            void Ws(params ReadOnlySpan<(string K, string V)> ps) { foreach (var (k, v) in ps) w.WriteString(k, v); }
            void Wn(params ReadOnlySpan<(string K, long V)> ps) { foreach (var (k, v) in ps) w.WriteNumber(k, v); }
            void Wb(params ReadOnlySpan<(string K, bool V)> ps) { foreach (var (k, v) in ps) w.WriteBoolean(k, v); }
            void Obj(string? name, Action body) { if (name != null) w.WriteStartObject(name); else w.WriteStartObject(); body(); w.WriteEndObject(); }
            Obj(null, () => {
                Ws(("kind", "dart-diagnostic-bundle"), ("generatedAt", DateTimeOffset.UtcNow.ToString("O"))); Wn(("schemaVersion", 1));
                Obj("application", () => {
                    Ws(("version", AppVersion), ("runtime", RuntimeInformation.FrameworkDescription),
                    ("platform", "win32"), ("arch", RuntimeInformation.OSArchitecture.ToString()),
                    ("osRelease", Environment.OSVersion.VersionString)); Wn(("workingSetBytes", Environment.WorkingSet));
                });
                Obj("runtime", () => {
                    Ws(("core", "Fletch"), ("coreType", CoreTypeFletch), ("coreVersion", ver ?? "missing"));
                    Wb(("running", core.IsRunning), ("systemProxy", systemProxyOn));
                    Wn(("profileCount", store.ListSubscriptions().Count));
                    if (fi != null) {
                        Ws(("geodataBackend", fi.GeodataBackend ?? "none"));
                        Wn(("fgdGeositeCategories", fi.FgdGeositeCategories), ("fgdGeoipCategories", fi.FgdGeoipCategories));
                    }
                    if (sub != null) Obj("activeProfile", () => {
                        Ws(("format", sub.Format));
                        Wn(("nodeCount", sub.NodeCount), ("providerCount", sub.ProviderCount));
                    });
                });
                Obj("settings", () => {
                    Ws(("coreType", CoreTypeFletch), ("logLevel", s.LogLevel), ("dnsStrategy", s.DnsStrategy),
                        ("clashMode", s.ClashMode), ("smartMode", s.SmartMode), ("theme", s.Theme), ("language", s.Language));
                    Wn(("mixedPort", s.MixedPort), ("clashApiPort", s.ClashApiPort), ("smartRegionCount", s.SmartRegions.Count));
                    Wb(("enableTun", s.EnableTun), ("systemProxyOnStart", s.AutoSetSystemProxy), ("enableIpv6", s.EnableIpv6),
                        ("enableDnsOverride", s.EnableDnsOverride), ("useBuiltinRules", s.UseBuiltinRules));
                });
                w.WritePropertyName("network"); JsonSerializer.Serialize(w, diag, Jc.Default.NetworkDiagResult);
                w.WriteStartArray("logs");
                for (var i = 0; i < logs.Count; i++)
                    Obj(null, () => { Wn(("sequence", logs[i].Sequence)); Ws(("line", redLogs[i])); });
                w.WriteEndArray();
                Obj("privacy", () => Wb(("subscriptionUrlsRemoved", true), ("credentialsRemoved", true),
                    ("generatedProxyDefinitionsIncluded", false)));
            });
        }
        await CA(Fu.WriteBytesAtomicAsync(destinationPath, ms.GetBuffer().AsMemory(0, (int)ms.Length), flushToDisk: false, ct)); return destinationPath;
    }
    public string RedactForExport(string? text) => RedactWithMatcher(text, GetCachedSecretMatcher());
    public async Task<string> RedactForExportAsync(string? text, CancellationToken ct = default) =>
        RedactWithMatcher(text, await CA(GetCachedSecretMatcherAsync(ct)));
    internal Task WarmSecretMatcherAsync(CancellationToken ct = default) => GetCachedSecretMatcherAsync(ct);
    internal void ScheduleSecretMatcherWarmup(bool onlyIfWarmed = false) {
        if (onlyIfWarmed) {
            lock (_secretCacheLock) {
                if (_secretCache == null && _secretCacheRebuild == null) return;
            }
        }
        Task<SecretMatcher?> task;
        using (ExecutionContext.SuppressFlow())
            task = GetCachedSecretMatcherAsync();
        if (!task.IsCompletedSuccessfully) {
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
    internal static void ParseBareDnsHostPort(string spec, out string host, out int port) { if (!TrySplitHostPort(spec, out host, out port)) port = 53; }
    private SecretMatcher? GetCachedSecretMatcher() {
        var (sv, sec) = (store.SecretMaterialVersion, core.ClashApiSecret ?? "");
        Task<SecretMatcher?>? existingTask = null;
        TaskCompletionSource<SecretMatcher?>? ownedTcs = null;
        object? token = null;
        lock (_secretCacheLock) {
            if (_secretCache is { } c && c.SecretVer == sv && Eq(c.ApiSecret, sec)) return c.Matcher;
            if (_secretCacheRebuild is { } inflight && inflight.SecretVer == sv && Eq(inflight.ApiSecret, sec)) {
                existingTask = inflight.Task;
            } else {
                ownedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                token = new object();
                _secretCacheRebuild = (sv, sec, ownedTcs.Task, token);
            }
        }
        if (existingTask != null) return existingTask.GetAwaiter().GetResult();
        try {
            var m = BuildAndCacheSecretMatcher(sv, sec, token);
            ownedTcs!.TrySetResult(m);
            return m;
        } catch (Exception ex) {
            ownedTcs!.TrySetException(ex);
            _ = ownedTcs.Task.Exception;
            throw;
        }
    }
    private Task<SecretMatcher?> GetCachedSecretMatcherAsync(CancellationToken ct = default) {
        if (ct.IsCancellationRequested) return Task.FromCanceled<SecretMatcher?>(ct);
        var (sv, sec) = (store.SecretMaterialVersion, core.ClashApiSecret ?? "");
        Task<SecretMatcher?> task;
        lock (_secretCacheLock) {
            if (_secretCache is { } c && c.SecretVer == sv && Eq(c.ApiSecret, sec))
                return Task.FromResult(c.Matcher);
            if (_secretCacheRebuild is { } inflight && inflight.SecretVer == sv && Eq(inflight.ApiSecret, sec)) {
                task = inflight.Task;
            } else {
                var token = new object();
                task = Task.Run(() => BuildAndCacheSecretMatcher(sv, sec, token));
                _secretCacheRebuild = (sv, sec, task, token);
            }
        }
        return ct.CanBeCanceled ? task.WaitAsync(ct) : task;
    }
    private SecretMatcher? BuildAndCacheSecretMatcher(long sv, string sec, object? token) {
        SecretMatcher? m = null;
        var built = false;
        try {
            m = SecretMatcher.Build(HarvestSecrets());
            Interlocked.Increment(ref _secretMatcherBuildCountForTest);
            built = true;
            return m;
        } finally {
            if (built || token != null) {
                lock (_secretCacheLock) {
                    if (built && store.SecretMaterialVersion == sv && Eq(core.ClashApiSecret ?? "", sec))
                        _secretCache = (sv, sec, m);
                    if (token != null && _secretCacheRebuild is { } inflight && ReferenceEquals(inflight.Token, token))
                        _secretCacheRebuild = null;
                }
            }
        }
    }
    private static readonly string[] RawProxySensitiveKeys = [
        "password", "uuid", "token", "auth", "auth-str", "username", "secret",
        "obfs-password", "private-key", "public-key", "short-id", "psk", "server",
        "authorization", "proxy-authorization", "cookie", "x-api-key", "api-key"
    ];
    private static void HarvestRawProxySecrets(Dictionary<string, JsonElement>? raw, Action<string?> add) {
        if (raw is not { Count: > 0 }) return;
        static bool IsSensitive(string key) {
            foreach (var k in RawProxySensitiveKeys) if (EqIc(key, k)) return true;
            return false;
        }
        void Visit(JsonElement el, int depth) {
            if (depth > 4 || el.ValueKind != JsonValueKind.Object) return;
            foreach (var p in el.EnumerateObject()) {
                if (p.Value.ValueKind == JsonValueKind.String && IsSensitive(p.Name)) add(p.Value.GetString());
                else if (p.Value.ValueKind == JsonValueKind.Object) Visit(p.Value, depth + 1);
            }
        }
        foreach (var (k, v) in raw) {
            if (v.ValueKind == JsonValueKind.String && IsSensitive(k)) add(v.GetString());
            else if (v.ValueKind == JsonValueKind.Object) Visit(v, 1);
        }
    }
    internal List<string> HarvestSecrets() {
        BeforeHarvestSecretsHookForTest?.Invoke();
        var set = new HashSet<string>(ScOrd);
        void AddAll(bool prio, params ReadOnlySpan<string?> vs) { foreach (var v in vs) if (HasText(v) && v.Trim() is { Length: >= 4 } t && (prio || set.Count < 4000)) set.Add(t); }
        void AddUrl(string? uRaw) {
            if (Blank(uRaw)) return; AddAll(true, uRaw);
            if (!Uri.TryCreate(uRaw.Trim(), UriKind.Absolute, out var u)) return;
            AddAll(true, u.UserInfo, u.Query.TrimStart('?'));
            foreach (var seg in u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
                if (seg.Length >= 8 && !EqIc(seg, "download") && !EqIc(seg, "subscribe") && !EqIc(seg, "dns-query"))
                    AddAll(true, seg);
        }
        AddAll(true, core.ClashApiSecret, store.RootDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.UserName);
        var curSettings = store.GetSettings();
        Ccb.HarvestMainConfigSecrets(curSettings.MainConfigYaml, v => AddAll(true, v), AddUrl);
        Ccb.HarvestMainConfigSecrets(curSettings.GlobalProfileMergeYaml, v => AddAll(true, v), AddUrl);
        foreach (var crs in store.ListCustomRuleSets()) AddUrl(crs.Url);
        List<HydratedSubscription> loaded = [];
        foreach (var meta in store.ListSubscriptions()) {
            AddUrl(meta.Url);
            Ccb.HarvestMainConfigSecrets(meta.OverrideYaml, v => AddAll(true, v), AddUrl);
            if (store.GetSubscription(meta.Id, populateCache: false) is not { } full) continue; loaded.Add(full);
            foreach (var rp in full.ClashRuleProviders.Values) AddUrl(rp.Url);
            foreach (var pp in full.ClashProxyProviders.Values)
                if (pp.TryGetValue("url", out var el) && el.ValueKind == JsonValueKind.String) AddUrl(el.GetString());
        }
        foreach (var n in store.ListCustomNodes().Select(static r => r.Node).Concat(loaded.SelectMany(static f => f.Nodes))) {
            if (set.Count >= 4000) break;
            if (n != null) {
                AddAll(false, n.Password, n.Uuid, n.AuthStr, n.Username, n.ObfsPassword, n.Server,
                    n.Reality?.PublicKey, n.Reality?.ShortId);
                HarvestRawProxySecrets(n.RawProxy, v => AddAll(false, v));
            }
        }
        return [.. set.OrderByDescending(static s => s.Length)];
    }
    private static string RedactWithMatcher(string? text, SecretMatcher? m) =>
        string.IsNullOrEmpty(text) ? "" : ApplyRegexRedaction(m != null ? m.Redact(text) : text);
    private static string ApplyRegexRedaction(string s) {
        if (s.Contains('-')) s = UuidRegex().Replace(s, "<uuid>");
        if (s.AsSpan().IndexOfAny(':', '=') >= 0) s = InlineSecretKeyRegex().Replace(s, "$1$2<redacted>");
        return !s.Contains("://", Ord) ? s : UrlRedactRegex().Replace(s, static m => {
            var raw = m.Value; var sc = raw[..raw.IndexOf("://", Ord)].ToLowerInvariant();
            if (sc is "ss" or "trojan" or "vmess" or "vless" or "hysteria" or "hysteria2" or "hy2" or "tuic" or "anytls" or "halo")
                return $"{sc}://<redacted>";
            return Uri.TryCreate(raw, UriKind.Absolute, out var u)
                ? $"{u.Scheme}://{u.Host}{u.AbsolutePath}{(string.IsNullOrEmpty(u.Query) ? "" : "?<redacted>")}" : "<redacted-url>";
        });
    }
    private sealed class SecretMatcher(SearchValues<string>? sv, string? single, HashSet<string> set, int fixedLen,
        Dictionary<char, int[]>? lenMap) {
        public static SecretMatcher? Build(IReadOnlyList<string> secrets) {
            HashSet<string> hs = new(secrets.Count, ScIc); int minL = int.MaxValue, maxL = 0;
            for (var i = 0; i < secrets.Count; i++)
                if (secrets[i] is { Length: > 0 } s && hs.Add(s)) { if (s.Length < minL) minL = s.Length; if (s.Length > maxL) maxL = s.Length; }
            if (hs.Count == 0) return null;
            Dictionary<char, int[]>? lm = null;
            if (minL != maxL) {
                Dictionary<char, HashSet<int>> byC = new();
                foreach (var s in hs) {
                    var c = char.ToUpperInvariant(s[0]);
                    if (!byC.TryGetValue(c, out var ls)) byC[c] = ls = []; ls.Add(s.Length);
                }
                lm = new(byC.Count);
                foreach (var (c, ls) in byC) { var a = ls.ToArray(); Array.Sort(a); Array.Reverse(a); lm[c] = a; }
            }
            int k = Math.Min(minL, 4); HashSet<string> pfxs = new(Math.Min(hs.Count, 64), ScIc);
            var pfxLk = pfxs.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var s in hs) if (!pfxLk.Contains(s.AsSpan(0, k))) pfxs.Add(s[..k]);
            return pfxs.Count == 1 ? new(null, pfxs.First(), hs, minL == maxL ? minL : 0, lm)
                : new(SearchValues.Create([.. pfxs], IC), null, hs, minL == maxL ? minL : 0, lm);
        }
        private int NextHit(ReadOnlySpan<char> s) => single != null ? s.IndexOf(single, IC) : s.IndexOfAny(sv!);
        public string Redact(string text) {
            var span = text.AsSpan(); var hit = NextHit(span); if (hit < 0) return text;
            var (lk, sb) = (set.GetAlternateLookup<ReadOnlySpan<char>>(), new StringBuilder(text.Length));
            for (var pos = 0; ;) {
                var abs = pos + hit; if (abs > pos) sb.Append(span[pos..abs]);
                var rem = span[abs..]; var ml = 0;
                if (fixedLen > 0) { if (fixedLen <= rem.Length && lk.Contains(rem[..fixedLen])) ml = fixedLen; } else if (lenMap!.TryGetValue(char.ToUpperInvariant(rem[0]), out var lens))
                    foreach (var l in lens) if (l <= rem.Length && lk.Contains(rem[..l])) { ml = l; break; }
                if (ml > 0) { sb.Append("<redacted>"); pos = abs + ml; } else { sb.Append(span[abs]); pos = abs + 1; }
                if (pos >= span.Length || (hit = NextHit(span[pos..])) < 0)
                    return (pos < span.Length ? sb.Append(span[pos..]) : sb).ToString();
            }
        }
    }
}
