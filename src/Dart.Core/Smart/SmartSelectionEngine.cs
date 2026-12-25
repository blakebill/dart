using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using static System.Math;
using static Dart.Core.Models.Rt;

namespace Dart.Core.Smart;

/// <summary>
/// Read-only client telemetry projection and physical network fingerprint service backed by
/// Fletch Smart v2 (<c>/proxies/{name}/smart</c> and <c>/smart/decisions</c>).
/// Automatic node selection, probing, bucketing, hysteresis, and failover live exclusively
/// inside the Fletch kernel so the client never overrides Smart v2 with stale PUT requests.
/// </summary>
public sealed partial class SmartSelectionEngine {
    private static readonly Lock NetFpLock = new();
    private static string? _cachedNetFp;
    private static long _netFpUntil;
    private static bool _netChangeSub;

    private readonly Lock _gate = new();
    private string _activeProfileId = "";
    private SmartInspectResponse? _latestInspect;
    private Dictionary<string, SmartNodeQuality> _qualities = new(ScOrd);

    [GeneratedRegex(@"(^|[\s_-])(dart|tun\d*|meta|sing-tun|wintun)([\s_-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex TunnelNicRegex();

    public SmartSelectionEngine() { }

    public SmartInspectResponse? LatestInspect { get { lock (_gate) return _latestInspect; } }

    public void ActivateContext(string activeProfileId) {
        lock (_gate) {
            if (!Eq(_activeProfileId, activeProfileId)) {
                _activeProfileId = activeProfileId ?? "";
                _latestInspect = null;
                _qualities = new(ScOrd);
            }
        }
    }

    public void Reset() {
        lock (_gate) {
            _latestInspect = null;
            _qualities = new(ScOrd);
        }
    }

    /// <summary>
    /// Updates the client-side read-only quality map from Fletch's <c>GET /proxies/{name}/smart</c> snapshot.
    /// </summary>
    public void UpdateFromKernelInspect(SmartInspectResponse? inspect) {
        if (inspect == null) return;
        var next = new Dictionary<string, SmartNodeQuality>(inspect.Members.Count, ScOrd);
        foreach (var m in inspect.Members) {
            if (Blank(m.Tag)) continue;
            next[m.Tag] = MapMemberQuality(m);
        }
        lock (_gate) {
            _latestInspect = inspect;
            _qualities = next;
        }
    }

    public Dictionary<string, SmartNodeQuality> GetNodeQualities() {
        lock (_gate) return new(_qualities, ScOrd);
    }

    public string? ResolveEffectiveSmartNow(string? rawSmartNow) {
        SmartInspectResponse? inspect;
        Dictionary<string, SmartNodeQuality> qualities;
        lock (_gate) (inspect, qualities) = (_latestInspect, _qualities);
        return ResolveEffectiveSmartNow(rawSmartNow, inspect, qualities);
    }

    public static string? ResolveEffectiveSmartNow(
        string? rawSmartNow, SmartInspectResponse? inspect,
        IReadOnlyDictionary<string, SmartNodeQuality>? qualities) {
        if (!Blank(inspect?.Preferred)) return inspect.Preferred;
        bool IsKnownDead(string? tag) =>
            !Blank(tag) && qualities != null && qualities.TryGetValue(tag, out var q) && !q.Alive;
        if (!Blank(rawSmartNow) && !IsKnownDead(rawSmartNow)) return rawSmartNow;
        var latest = GetLatestRouteDecision(inspect?.Decisions)?.Selected;
        if (!Blank(latest) && !IsKnownDead(latest)) return latest;
        if (inspect?.Members is { Count: > 0 } members) {
            SmartMemberTelemetry? best = null;
            var bestHasData = false;
            var bestCost = double.PositiveInfinity;
            foreach (var m in members) {
                if (!m.Alive || Blank(m.Tag)) continue;
                var hasData = m.Samples > 0 || m.UrlTestLatencyMs > 0;
                var cost = double.IsFinite(m.Cost) ? Max(0.0, m.Cost) : double.PositiveInfinity;
                if (best == null
                    || (hasData && !bestHasData)
                    || (hasData == bestHasData && cost < bestCost)) {
                    best = m;
                    bestHasData = hasData;
                    bestCost = cost;
                }
            }
            if (best != null) return best.Tag;
        }
        return rawSmartNow;
    }

    public static SmartNodeQuality MapMemberQuality(SmartMemberTelemetry m) {
        double? rtt = m.Samples > 0 && m.EwmaRttMs > 0 && double.IsFinite(m.EwmaRttMs)
            ? m.EwmaRttMs
            : m.UrlTestLatencyMs > 0 ? m.UrlTestLatencyMs : null;
        var displayDelay = rtt.HasValue ? (int?)Max(1, (int)Round(rtt.Value)) : null;
        var failRate = double.IsFinite(m.FailureRate) ? Clamp(m.FailureRate, 0.0, 1.0) : 0.0;
        var jitter = double.IsFinite(m.JitterMs) ? Max(0.0, m.JitterMs) : 0.0;
        var tp = double.IsFinite(m.ThroughputKbps) ? Max(0.0, m.ThroughputKbps) : 0.0;
        string level;
        int? score;
        if (!m.Alive) {
            level = "offline";
            score = 0;
        } else if (m.Samples == 0 && m.UrlTestLatencyMs <= 0) {
            level = "unknown";
            score = null;
        } else {
            var effRtt = rtt ?? 450.0;
            var baseScore = effRtt switch {
                <= 40.0 => 100.0 - (effRtt / 40.0) * 4.0,
                <= 120.0 => 96.0 - ((effRtt - 40.0) / 80.0) * 12.0,
                <= 260.0 => 84.0 - ((effRtt - 120.0) / 140.0) * 18.0,
                <= 520.0 => 66.0 - ((effRtt - 260.0) / 260.0) * 20.0,
                _ => Max(12.0, 46.0 - ((effRtt - 520.0) / 480.0) * 34.0),
            };
            var failPenalty = failRate * 32.0;
            var consecPenalty = Min(35.0, Max(0, m.ConsecutiveFails) * 16.0);
            var jitterPenalty = jitter <= 20.0 ? 0.0 : Min(12.0, (jitter - 20.0) * 0.09);
            var tpBonus = tp > 0.0 ? Min(4.0, Log10(1.0 + tp / 2000.0) * 2.2) : 0.0;
            var sc = Clamp((int)Round(baseScore - failPenalty - consecPenalty - jitterPenalty + tpBonus), 5, 100);
            if (m.ConsecutiveFails >= 2) sc = Min(sc, 44);
            score = sc;
            level = sc >= 85 ? "excellent" : sc >= 70 ? "good" : sc >= 50 ? "fair" : "poor";
        }
        return new() {
            Level = level,
            Score = score,
            DisplayDelay = displayDelay,
            Ewma = rtt,
            FailureRate = failRate,
            ThroughputKbps = tp,
            JitterMs = jitter,
            Alive = m.Alive,
            Samples = m.Samples,
            ConsecutiveFails = m.ConsecutiveFails,
            Cost = double.IsFinite(m.Cost) ? Max(0.0, m.Cost) : 0.0,
        };
    }

    public static SmartDecisionEntry? GetLatestDecision(IReadOnlyList<SmartDecisionEntry>? decisions) {
        if (decisions == null || decisions.Count == 0) return null;
        SmartDecisionEntry? best = null;
        for (var i = 0; i < decisions.Count; i++) {
            var d = decisions[i];
            if (d != null && (best == null || d.Sequence > best.Sequence)) best = d;
        }
        return best;
    }

    public static SmartDecisionEntry? GetLatestRouteDecision(IReadOnlyList<SmartDecisionEntry>? decisions) {
        if (decisions == null || decisions.Count == 0) return null;
        SmartDecisionEntry? best = null;
        for (var i = 0; i < decisions.Count; i++) {
            var d = decisions[i];
            if (d == null || Blank(d.Selected) || IsAdminWildcardUnpin(d)) continue;
            if (best == null || d.Sequence > best.Sequence) best = d;
        }
        return best;
    }

    public static string FormatModeLabel(string? mode, bool isEn) => (mode?.Trim().ToLowerInvariant()) switch {
        "latency" => isEn ? "Low Latency" : "低延迟优先",
        "stable" => isEn ? "Stability First" : "稳定性优先",
        _ => isEn ? "Balanced" : "均衡选路",
    };

    public static string FormatDecisionReason(string? reason, bool isEn) {
        if (Blank(reason)) return isEn ? "Auto-routed" : "智能调度";
        var norm = reason.Trim().ToLowerInvariant().Replace('-', '_');
        return norm switch {
            "initial" or "init" or "cold_start" or "bootstrap" => isEn ? "Initial route" : "初始选路",
            "periodic" or "rebalance" or "better_cost" or "cost_improved" or "score_improved" =>
                isEn ? "Auto-optimized" : "自动择优",
            "hedged_win" or "hedge_win" or "fast_fallback" => isEn ? "Parallel race winner" : "并发竞速胜出",
            "soft_fail_latency" or "high_latency" or "degraded" or "congestion" =>
                isEn ? "High-latency switch" : "高延迟自动切换",
            "hard_fail" or "dial_error" or "connect_fail" or "dead" or "timeout" =>
                isEn ? "Failover on error" : "故障自动切换",
            "relay_retry" or "retry" => isEn ? "Retry failover" : "重试自动切换",
            "ecmp_reroll" or "load_balance" => isEn ? "Load balanced" : "负载均衡分流",
            "probe_recovered" or "conn_recovered" or "recovered" => isEn ? "Node recovered" : "节点恢复回切",
            "manual_pin" or "pinned" => isEn ? "Manually pinned" : "手动固定",
            "manual_unpin" or "unpinned" => isEn ? "Auto-routing resumed" : "已恢复自动选路",
            "evict" or "idle" or "ttl_expired" => isEn ? "Route refreshed" : "路由刷新",
            _ => isEn ? norm.Replace('_', ' ') : "智能调度",
        };
    }

    public static string FormatQualityBadgeText(SmartNodeQuality? q, bool isEn) {
        if (q == null || Blank(q.Level) || EqIc(q.Level, "unknown")) return "";
        if (EqIc(q.Level, "offline") || !q.Alive) return isEn ? "Offline" : "离线";
        var tier = QualityTierLabel(q.Level, isEn);
        return q.Score is int sc and > 0 ? (isEn ? $"{sc} · {tier}" : $"{sc}分 · {tier}") : tier;
    }

    public static string? FormatQualityTooltip(SmartNodeQuality? q, bool isEn) {
        if (q == null || Blank(q.Level) || EqIc(q.Level, "unknown")) return null;
        if (!q.Alive || EqIc(q.Level, "offline")) {
            var failInfo = q.ConsecutiveFails > 0
                ? (isEn ? $" ({q.ConsecutiveFails} consecutive failures)" : $"（连续失败 {q.ConsecutiveFails} 次）")
                : "";
            return isEn ? $"Node unreachable{failInfo}" : $"节点当前不可达{failInfo}";
        }
        var tier = QualityTierLabel(q.Level, isEn);
        var ic = CultureInfo.InvariantCulture;
        List<string> parts = [
            q.Score is int sc and > 0
                ? (isEn ? $"Smart Score {sc}/100 ({tier})" : $"综合评分 {sc}/100（{tier}）")
                : $"Smart ({tier})",
        ];
        if (q.Ewma is double ewma and > 0 && double.IsFinite(ewma))
            parts.Add(isEn ? $"Smooth RTT {ewma.ToString("0", ic)} ms" : $"平滑延迟 {ewma.ToString("0", ic)} ms");
        if (double.IsFinite(q.JitterMs) && q.JitterMs >= 0.5)
            parts.Add(isEn ? $"Jitter {q.JitterMs.ToString("0", ic)} ms" : $"抖动 {q.JitterMs.ToString("0", ic)} ms");
        if (double.IsFinite(q.ThroughputKbps) && q.ThroughputKbps >= 50.0) {
            var mbps = (q.ThroughputKbps / 1000.0).ToString("0.0", ic);
            parts.Add(isEn ? $"Bandwidth {mbps} Mbps" : $"测得带宽 {mbps} Mbps");
        }
        if (q.Samples > 0) {
            var fail = double.IsFinite(q.FailureRate) ? q.FailureRate : 0.0;
            var okPct = Clamp((1.0 - fail) * 100.0, 0.0, 100.0).ToString("0.#", ic);
            parts.Add(isEn ? $"Success {okPct}% ({q.Samples} samples)" : $"成功率 {okPct}%（{q.Samples} 次采样）");
        }
        return string.Join(" · ", parts);
    }

    public static string FormatStrategyCardSubtitle(bool isEn) =>
        isEn
            ? "Heuristic traffic-learning engine with seamless dispatch"
            : "启发式流量学习引擎，毫秒级无感调度";

    public static string FormatDashboardSmartSummary(SmartInspectResponse? si, bool isEn) {
        if (si == null) return "";
        if (!Blank(si.Preferred)) {
            var p = StripFlagPrefix(si.Preferred);
            return isEn ? $"Smart Routing: Pinned → {p}" : $"智能选路：已手动固定 → {p}";
        }
        var mode = FormatModeLabel(si.Mode, isEn);
        var bCnt = si.Buckets?.Count ?? 0;
        var d = GetLatestRouteDecision(si.Decisions);
        if (d != null) {
            var b = d.Bucket?.Trim();
            var rh = d.RawHost?.Trim();
            var host = !Blank(b) && b != "*" ? b : (!Blank(rh) && rh != "*" ? rh : "");
            var target = StripFlagPrefix(d.Selected);
            var reason = FormatDecisionReason(d.Reason, isEn);
            var routePart = host.Length > 0 ? $"{host} → {target}" : target;
            return bCnt > 0
                ? (isEn
                    ? $"Smart Routing ({mode}) · {bCnt} sites · Latest: {routePart} ({reason})"
                    : $"智能选路（{mode}）· 已分流 {bCnt} 个站点 · 最近：{routePart}（{reason}）")
                : (isEn
                    ? $"Smart Routing ({mode}) · Latest: {routePart} ({reason})"
                    : $"智能选路（{mode}）· 最近：{routePart}（{reason}）");
        }
        var mCnt = si.Members?.Count ?? 0;
        return bCnt > 0
            ? (isEn
                ? $"Smart Routing ({mode}) · {mCnt} nodes · {bCnt} active sites"
                : $"智能选路（{mode}）· 监控 {mCnt} 个节点 · 已分流 {bCnt} 个站点")
            : (isEn
                ? $"Smart Routing ({mode}) · Monitoring {mCnt} nodes"
                : $"智能选路（{mode}）· 监控 {mCnt} 个节点，按站点自动择优");
    }

    private static bool IsAdminWildcardUnpin(SmartDecisionEntry d) {
        var r = d.Reason?.Trim();
        if (!EqIc(r, "manual_unpin") && !EqIc(r, "unpinned") && !EqIc(r, "manual-unpin")) return false;
        return Blank(d.Bucket) || d.Bucket.Trim() == "*";
    }

    private static string QualityTierLabel(string? level, bool isEn) => (level?.Trim().ToLowerInvariant()) switch {
        "excellent" => isEn ? "Excellent" : "极佳",
        "good" => isEn ? "Good" : "良好",
        "fair" or "mid" => isEn ? "Fair" : "一般",
        "poor" or "bad" => isEn ? "Poor" : "较差",
        "offline" or "unavailable" => isEn ? "Offline" : "离线",
        _ => isEn ? "Poor" : "较差",
    };

    private static string StripFlagPrefix(string? raw) {
        if (Blank(raw)) return "";
        var s = raw.AsSpan().Trim();
        var i = 0;
        while (i + 1 < s.Length && s[i] == '\uD83C' && s[i + 1] is >= '\uDDE6' and <= '\uDDFF') {
            i += 2;
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }
        return i == 0 || i >= s.Length ? (s.Length == raw.Length ? raw : s.ToString()) : s[i..].ToString();
    }

    public static string ComputeNetworkFingerprint() {
        var now = Environment.TickCount64;
        lock (NetFpLock) {
            if (_cachedNetFp != null && now < _netFpUntil) return _cachedNetFp;
            if (!_netChangeSub) {
                Try(static () => {
                    NetworkChange.NetworkAddressChanged += static (_, _) => {
                        lock (NetFpLock) _netFpUntil = 0;
                    };
                    _netChangeSub = true;
                });
            }
        }
        var fp = Try(static () => {
            List<string> parts = [];
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()) {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                if (TunnelNicRegex().IsMatch(nic.Name) || TunnelNicRegex().IsMatch(nic.Description)) continue;
                var props = nic.GetIPProperties();
                var gws = props.GatewayAddresses
                    .Where(static g => g.Address is { AddressFamily: AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 }
                        && !g.Address.IsIPv6LinkLocal)
                    .Select(static g => g.Address.ToString())
                    .Distinct(ScOrd)
                    .OrderBy(static x => x, ScOrd)
                    .ToList();
                var v4 = props.UnicastAddresses
                    .Where(static u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(static u => u.Address.ToString())
                    .FirstOrDefault() ?? "";
                if (gws.Count > 0 || v4.Length > 0)
                    parts.Add($"{nic.NetworkInterfaceType}:{nic.Id}:{string.Join(',', gws)}:{v4}");
            }
            if (parts.Count == 0) return "";
            parts.Sort(ScOrd);
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', parts))))[..16];
        }, "");
        lock (NetFpLock) (_cachedNetFp, _netFpUntil) = (fp, now + 3_000);
        return fp;
    }
}
