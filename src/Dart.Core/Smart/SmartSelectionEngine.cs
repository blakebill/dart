using System.Buffers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using Dart.Core.Storage;
using Fu = Dart.Core.Storage.FileUtils;
using Jc = Dart.Core.Serialization.DartJsonContext;
using static System.Math;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Models.Rt;

namespace Dart.Core.Smart;

file static class M { public static Dictionary<string, T> D<T>(Dictionary<string, T>? v = null) => v ?? new(ScOrd); }

public sealed class SmartStoreDocument {
    public int Version { get; set; } = 1;
    public Dictionary<string, SmartContextEntry> Contexts { get; set => field = M.D(value); } = M.D<SmartContextEntry>();
}
public sealed class SmartContextEntry {
    public long SavedAt { get; set; }
    public string? Selected { get; set; }
    public long SelectedAt { get; set; }
    public string NetworkKey { get; set => field = value ?? ""; } = "";
    public Dictionary<string, string> Identities { get; set => field = M.D(value); } = M.D<string>();
    public Dictionary<string, SmartNodeState> Nodes { get; set => field = M.D(value); } = M.D<SmartNodeState>();
    public Dictionary<string, SmartNetworkSnapshot> NetworkContexts { get; set => field = M.D(value); } = M.D<SmartNetworkSnapshot>();
}
public sealed class SmartNetworkSnapshot {
    public long SavedAt { get; set; }
    public string? Selected { get; set; }
    public Dictionary<string, SmartNodeState> Nodes { get; set => field = M.D(value); } = M.D<SmartNodeState>();
}
public sealed class SmartHealthSignal {
    public double FailureRate { get; set; }
    public double SoftFails { get; set; }
    public long LastSuccess { get; set; }
    public long LastFailure { get; set; }
    public void Decay(double factor) => (FailureRate, SoftFails) = (FailureRate * factor, SoftFails * factor);
    public SmartHealthSignal Clone() => (SmartHealthSignal)MemberwiseClone();
}
public sealed class RouteDetectorArm {
    public int Count { get; set; }
    public double? Mean { get; set; }
    public double Deviation { get; set; }
    public double Positive { get; set; }
    public double Negative { get; set; }
    public int UpStreak { get; set; }
    public int DownStreak { get; set; }
    public RouteDetectorArm Clone() => (RouteDetectorArm)MemberwiseClone();
}
public sealed class RouteChangeState {
    public RouteDetectorArm Primary { get; set => field = value ?? new(); } = new();
    public RouteDetectorArm Secondary { get; set => field = value ?? new(); } = new();
    public string? PrimaryDirection { get; set; }
    public long PrimaryAt { get; set; }
    public string? SecondaryDirection { get; set; }
    public long SecondaryAt { get; set; }
    public RouteChangeState Clone() {
        var c = (RouteChangeState)MemberwiseClone();
        (c.Primary, c.Secondary) = (Primary.Clone(), Secondary.Clone());
        return c;
    }
}
public sealed class SmartNodeState {
    public string Identity { get; set => field = value ?? ""; } = "";
    public int Attempts { get; set; }
    public double EffectiveAttempts { get; set; }
    public int Samples { get; set; }
    public double EffectiveSamples { get; set; }
    public double StabilitySamples { get; set; }
    public double? PrimaryEwma { get; set; }
    public double? SecondaryEwma { get; set; }
    public double? Ewma { get; set; }
    public double DelayMean { get; set; }
    public double DelayM2 { get; set; }
    public double Jitter { get; set; }
    public double PeakJitter { get; set; }
    public double FailureRate { get; set; }
    public int ConsecutiveFailures { get; set; }
    public long CooldownUntil { get; set; }
    public long LastSeen { get; set; }
    public long LastSuccess { get; set; }
    public long LastFailure { get; set; }
    public int SuccessSinceFailure { get; set; }
    public double TrafficEvidence { get; set; }
    public double SoftFails { get; set; }
    public bool HealthUnavailable { get; set; }
    public double ConnectionFailureRate { get; set; }
    public long LastConnectionFailure { get; set; }
    public int? DisplayDelay { get; set; }
    public long LastDecay { get; set; }
    public SmartHealthSignal Tcp { get; set => field = value ?? new(); } = new();
    public SmartHealthSignal Udp { get; set => field = value ?? new(); } = new();
    public SmartHealthSignal Handshake { get; set => field = value ?? new(); } = new();
    public SmartHealthSignal FirstByte { get; set => field = value ?? new(); } = new();
    public RouteChangeState RouteChange { get; set => field = value ?? new(); } = new();
    public SmartNodeState Clone() {
        var c = (SmartNodeState)MemberwiseClone();
        (c.Tcp, c.Udp) = (Tcp.Clone(), Udp.Clone());
        (c.Handshake, c.FirstByte, c.RouteChange) = (Handshake.Clone(), FirstByte.Clone(), RouteChange.Clone());
        return c;
    }
}
public readonly record struct SmartProbeSample(string Name, int? PrimaryDelayMs, int? SecondaryDelayMs, bool IsFresh = true);
public sealed record SmartModeParameters(
    double EwmaWeight, double JitterWeight, double FailurePenalty, double ConsecutiveFailurePenalty,
    double ExplorationBonusMs, double SelectionRiskWeight, double SwitchConfidenceZ, double SwitchThresholdMs,
    double SwitchThresholdRatio, int SwitchConfirmRounds, long MinDwellMs, long FailedDwellMs) {
    public static SmartModeParameters ForMode(string? mode) => (mode ?? "balanced").ToLowerInvariant() switch {
        "latency" => new(0.80, 0.65, 950, 280, 120, 0.20, 0.84, 12, 0.05, 1, 45_000, 4_000),
        "stable" => new(0.50, 1.20, 1200, 360, 45, 0.55, 1.64, 45, 0.18, 3, 300_000, 8_000),
        _ => new(0.62, 0.90, 950, 280, 90, 0.35, 0.90, 25, 0.10, 2, 120_000, 8_000)
    };
}

public sealed partial class SmartSelectionEngine {
    private const double Alpha = 0.30, FailAlpha = 0.25, SoftAlpha = 0.18;
    private const long StaleMs = 180_000, MaxAgeMs = 900_000, CoolBaseMs = 30_000, CoolMaxMs = 300_000, HoldMs = 180_000;
    private const int MaxContexts = 8, MaxFileBytes = 4 * 1024 * 1024;
    private static readonly double InvSample = -Log(2) / 900_000.0, InvStab = -Log(2) / 21_600_000.0, InvFail = -Log(2) / 480_000.0;
    private static readonly Lock NetFpLock = new();
    private static string? _cachedNetFp;
    private static long _netFpUntil;
    private static bool _netChangeSub;
    private struct DecayCache {
        public long Last;
        public double Sample, Stab, Fail;
    }
    private readonly string _stateFilePath;
    private readonly Lock _gate = new(), _flushLock = new();
    private SmartStoreDocument _storeDoc = new();
    private SmartModeParameters _params = SmartModeParameters.ForMode("balanced");
    private string _ctxHash = "";
    private string? _pendingChallenger;
    private double _pAvail = 1, _pStab = 1, _sAvail = 1, _sStab = 1;
    private long _outageUntil, _lastSavedAt;
    private int _pendingConfirms;
    private bool _dirty;
    [GeneratedRegex(@"(^|[\s_-])(dart|tun\d*|meta|sing-tun|wintun)([\s_-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex TunnelNicRegex();

    public SmartSelectionEngine(string rootDirectory) {
        _stateFilePath = Path.Combine(rootDirectory, "smart-model-state.json");
        LoadFromDisk();
    }
    public void SetMode(string mode) { lock (_gate) _params = SmartModeParameters.ForMode(mode); }
    private static double Ewma(double? prev, double s, double a) => prev.HasValue ? prev.Value * (1 - a) + s * a : s;
    private static double CapInc(double v) => Min(1000, v + 1);
    private static bool OkDelay(int? d) => d is > 0 and <= 120_000;
    private static double MedSorted(ReadOnlySpan<double> s) =>
        (s.Length & 1) == 1 ? s[s.Length / 2] : (s[s.Length / 2 - 1] + s[s.Length / 2]) * 0.5;
    private static void SelectKth(Span<double> a, int k) {
        int lo = 0, hi = a.Length - 1;
        while (lo < hi) {
            int mid = lo + ((hi - lo) >> 1);
            if (a[mid] < a[lo]) (a[lo], a[mid]) = (a[mid], a[lo]);
            if (a[hi] < a[lo]) (a[lo], a[hi]) = (a[hi], a[lo]);
            if (a[hi] < a[mid]) (a[mid], a[hi]) = (a[hi], a[mid]);
            double pivot = a[mid];
            int i = lo, j = hi;
            while (i <= j) {
                while (a[i] < pivot) i++;
                while (a[j] > pivot) j--;
                if (i <= j) (a[i], a[j], i, j) = (a[j], a[i], i + 1, j - 1);
            }
            if (k <= j) hi = j;
            else if (k >= i) lo = i;
            else return;
        }
    }
    private static double MedianInPlace(Span<double> a) {
        int n = a.Length, mid = n >> 1;
        SelectKth(a, mid);
        if ((n & 1) == 1) return a[mid];
        double loMax = a[0];
        for (var i = 1; i < mid; i++) if (a[i] > loMax) loMax = a[i];
        return (loMax + a[mid]) * 0.5;
    }
    private static bool IsUnusable(SmartNodeState st, long now) => !st.Ewma.HasValue
        || now - st.LastSuccess > MaxAgeMs || st.CooldownUntil > now || st.ConsecutiveFailures > 0 || st.HealthUnavailable;
    private static SmartNodeState GetOrCreateNodeLocked(SmartContextEntry ctx, string name, long now) =>
        ctx.Nodes.TryGetValue(name, out var st) ? st : ctx.Nodes[name] = new() { LastDecay = now };

    public void ActivateContext(string activeProfileId, string testUrl, IReadOnlyList<ProxyNode> nodes) {
        string hash = Fu.Sha256Hex($"dart:{activeProfileId}:{testUrl}")[..32];
        string legacy = Fu.Sha256Hex($"mihomo:{activeProfileId}:{testUrl}")[..32];
        var (netKey, now) = (ComputeNetworkFingerprint(), NowMs());
        lock (_gate) {
            (_ctxHash, _pendingChallenger, _pendingConfirms) = (hash, null, 0);
            var ctx = GetCtxLocked(now, legacy, netKey);
            if (!Eq(ctx.NetworkKey, netKey) && netKey.Length > 0) { TransitionNetworkLocked(ctx, netKey, now); _dirty = true; }
            ReconcileIdentitiesLocked(ctx, nodes);
            PruneContextsLocked();
        }
    }

    public void RecordSweep(IReadOnlyList<SmartProbeSample> samples, long? nowOverride = null) {
        if (samples.Count == 0) return;
        var now = nowOverride ?? NowMs();
        byte[]? bytes;
        lock (_gate) {
            var ctx = GetCtxLocked(now);
            var adj = SuppressOutageLocked(ctx, samples, now);
            UpdateSourceWeightsLocked(ctx, adj);
            double ps = 0.55 * Clamp(_pAvail * _pStab, 0.02, 1.0), ss = 0.45 * Clamp(_sAvail * _sStab, 0.02, 1.0);
            double wP = Clamp(ps / (ps + ss), 0.12, 0.88), wS = 1.0 - wP;
            DecayCache dec = default;
            foreach (var s in adj) {
                var st = GetOrCreateNodeLocked(ctx, s.Name, now);
                DecayNodeLocked(st, now, ref dec);
                st.LastSeen = now;
                if (!s.IsFresh) continue;
                (st.Attempts, st.EffectiveAttempts) = (st.Attempts + 1, CapInc(st.EffectiveAttempts));
                bool pOk = OkDelay(s.PrimaryDelayMs), sOk = OkDelay(s.SecondaryDelayMs);
                if (pOk || sOk) {
                    CheckRouteShiftLocked(st, pOk ? s.PrimaryDelayMs : null, sOk ? s.SecondaryDelayMs : null, now);
                    if (pOk) st.PrimaryEwma = Ewma(st.PrimaryEwma, s.PrimaryDelayMs!.Value, Alpha);
                    if (sOk) st.SecondaryEwma = Ewma(st.SecondaryEwma, s.SecondaryDelayMs!.Value, Alpha);
                    var b = st.PrimaryEwma.HasValue && st.SecondaryEwma.HasValue
                        ? st.PrimaryEwma.Value * wP + st.SecondaryEwma.Value * wS : st.PrimaryEwma ?? st.SecondaryEwma!.Value;
                    (st.DisplayDelay, st.Samples) = (pOk ? s.PrimaryDelayMs!.Value : s.SecondaryDelayMs!.Value, st.Samples + 1);
                    (st.EffectiveSamples, st.StabilitySamples) = (CapInc(st.EffectiveSamples), CapInc(st.StabilitySamples));
                    double pm = st.EffectiveSamples <= 1.0001 ? b : st.DelayMean, d = b - pm, pe = st.Ewma ?? b;
                    st.DelayMean = pm + d / Max(1.0, st.EffectiveSamples);
                    st.DelayM2 += d * (b - st.DelayMean);
                    (st.Jitter, st.Ewma) = (st.Jitter * (1 - Alpha) + Abs(b - pe) * Alpha, pe * (1 - Alpha) + b * Alpha);
                    st.PeakJitter = Max(st.Jitter, st.PeakJitter * 0.92);
                    st.FailureRate *= 1 - FailAlpha;
                    (st.ConsecutiveFailures, st.CooldownUntil, st.LastSuccess) = (0, 0, now);
                    if (st.LastFailure > 0) st.SuccessSinceFailure++;
                } else {
                    st.FailureRate += (1 - st.FailureRate) * FailAlpha;
                    st.ConsecutiveFailures = Min(16, st.ConsecutiveFailures + 1);
                    (st.LastFailure, st.SuccessSinceFailure) = (now, 0);
                    if (st.ConsecutiveFailures >= 2)
                        st.CooldownUntil = now + Min(CoolMaxMs, CoolBaseMs * (1L << Min(8, st.ConsecutiveFailures - 2)));
                }
            }
            _dirty = true;
            bytes = PrepareFlushLocked(now, false);
        }
        WriteFlushBytes(bytes);
    }

    public string? ChooseBestNode(
        IReadOnlyList<string> candidateNames, string? currentRuntimeNode,
        HashSet<string>? freshlyMeasuredNames = null, long? nowOverride = null) {
        int n = candidateNames.Count;
        if (n == 0) return null;
        var now = nowOverride ?? NowMs();
        lock (_gate) {
            int usable = 0, healthy = 0;
            bool selIn = false, rtIn = false;
            var (ctx, dp, sp) = (GetCtxLocked(now), ArrayPool<double>.Shared, ArrayPool<SmartNodeState?>.Shared);
            double[] ewPool = dp.Rent(n), scPool = dp.Rent(n);
            var stPool = sp.Rent(n);
            try {
                DecayCache dec = default;
                for (var i = 0; i < n; i++) {
                    var name = candidateNames[i];
                    if (!selIn && !string.IsNullOrEmpty(ctx.Selected) && Eq(name, ctx.Selected)) selIn = true;
                    if (!rtIn && !string.IsNullOrEmpty(currentRuntimeNode) && Eq(name, currentRuntimeNode)) rtIn = true;
                    if (!ctx.Nodes.TryGetValue(name, out var st)) { stPool[i] = null; continue; }
                    DecayNodeLocked(stPool[i] = st, now, ref dec);
                    if (IsUnusable(st, now)) continue;
                    ewPool[usable++] = st.Ewma!.Value;
                    if (st.EffectiveSamples >= 0.5) scPool[healthy++] = st.Ewma.Value;
                }
                double med = 100.0, mad = 15.0, accMs = 500.0;
                if (usable > 0) {
                    var ews = ewPool.AsSpan(0, usable);
                    med = MedianInPlace(ews);
                    if (healthy >= 5) {
                        var p75 = (int)((healthy - 1) * 0.75);
                        double q75;
                        if (healthy == usable) {
                            int mid = usable >> 1;
                            SelectKth(ews[mid..], p75 - mid);
                            q75 = ews[p75];
                        } else {
                            var hs = scPool.AsSpan(0, healthy);
                            SelectKth(hs, p75);
                            q75 = hs[p75];
                        }
                        accMs = Clamp(Round(q75 * 1.5), 400.0, 2000.0);
                    }
                    var diffs = scPool.AsSpan(0, usable);
                    for (var i = 0; i < usable; i++) diffs[i] = Abs(ews[i] - med);
                    mad = MedianInPlace(diffs);
                }
                double spread = Max(20.0, mad * 1.4826);
                double failPen = Clamp((450.0 + med + spread * 4.0) * Clamp(_params.FailurePenalty / 950.0, 0.6, 1.6), 450.0, 2000.0);
                double softPen = Max(120.0, failPen * 0.24), sScore = double.PositiveInfinity, rScore = double.PositiveInfinity;
                string? sName = null, rName = null;
                SmartNodeState? sSt = null, rSt = null;
                for (var i = 0; i < n; i++) {
                    if (stPool[i] is not { } st || IsUnusable(st, now)) continue;
                    var ew = st.Ewma!.Value;
                    if (sName != null && (ew >= accMs || med + (ew - med) * _params.EwmaWeight >= sScore)) continue;
                    var cost = SelectionCost(st, now, med, spread, failPen, softPen);
                    if (ew < accMs && (st.StabilitySamples < 4.5 || ComputeStabilityLevel(st, now) != "bad")) {
                        if (cost < sScore) (sScore, sName, sSt) = (cost, candidateNames[i], st);
                    } else if (sName == null && (ew >= accMs ? cost + 2000 + (ew - accMs) : cost) is var rc && rc < rScore) {
                        (rScore, rName, rSt) = (rc, candidateNames[i], st);
                    }
                }
                var strict = sName != null;
                var (best, bestScore, bestSt) = strict ? (sName, sScore, sSt) : (rName, rScore, rSt);
                if (best == null) return rtIn ? currentRuntimeNode : candidateNames[0];
                var inc = selIn ? ctx.Selected : rtIn ? currentRuntimeNode : null;
                if (string.IsNullOrEmpty(inc) || Eq(inc, best)) {
                    (ctx.Selected, _pendingChallenger, _pendingConfirms) = (best, null, 0);
                    if (ctx.SelectedAt <= 0) ctx.SelectedAt = now;
                    return best;
                }
                ctx.Nodes.TryGetValue(inc, out var incSt);
                var incFail = incSt == null || IsUnusable(incSt, now);
                var dialFail = incSt is { HealthUnavailable: true } && Max(incSt.Tcp.LastFailure, incSt.Handshake.LastFailure)
                    > Max(incSt.Tcp.LastSuccess, incSt.Handshake.LastSuccess);
                var dwell = incFail ? (dialFail ? 0 : _params.FailedDwellMs) : _params.MinDwellMs;
                if (ctx.SelectedAt > 0 && now - ctx.SelectedAt < dwell) return inc;
                if (!incFail && incSt != null) {
                    var incScore = SelectionCost(incSt, now, med, spread, failPen, softPen);
                    if (!strict && incSt.Ewma!.Value >= accMs) incScore += 2000 + (incSt.Ewma.Value - accMs);
                    double seB = StdErr(bestSt!, 15.0), seI = StdErr(incSt, 15.0);
                    var margin = Min(180.0, Min(spread * 3.0, _params.SwitchConfidenceZ * Sqrt(seB * seB + seI * seI)));
                    if (incScore <= bestScore + Max(_params.SwitchThresholdMs, incScore * _params.SwitchThresholdRatio) + margin) {
                        (_pendingChallenger, _pendingConfirms) = (null, 0);
                        return inc;
                    }
                    var fresh = freshlyMeasuredNames == null || freshlyMeasuredNames.Contains(best);
                    if (!Eq(_pendingChallenger, best)) (_pendingChallenger, _pendingConfirms) = (best, fresh ? 1 : 0);
                    else if (fresh) _pendingConfirms++;
                    if (_pendingConfirms < _params.SwitchConfirmRounds) return inc;
                }
                (ctx.Selected, ctx.SelectedAt, _pendingChallenger, _pendingConfirms, _dirty) = (best, now, null, 0, true);
                return best;
            } finally {
                Array.Clear(stPool, 0, n);
                sp.Return(stPool);
                dp.Return(ewPool);
                dp.Return(scPool);
            }
        }
    }

    public List<string> SelectProbeBatch(
        IReadOnlyList<ProxyNode> allNodes, string? currentSelected, bool force, ref int rotationCursor, int? maxBatchOverride = null) {
        var n = allNodes.Count;
        if (n == 0) return [];
        var cap = maxBatchOverride is > 0 ? Min(n, maxBatchOverride.Value) : (int?)null;
        if (n <= 16 && (cap == null || n <= cap.Value)) return [.. allNodes.Select(static x => x.Name)];
        var (now, hasCur) = (NowMs(), !string.IsNullOrEmpty(currentSelected) && allNodes.Any(x => x.Name == currentSelected));
        var target = Min(cap ?? n, force ? Min(n, 24) : Min(n, Max(16, (n + 9) / 10) + (hasCur ? 1 : 0)));
        lock (_gate) {
            var ctx = GetCtxLocked(now);
            var totAtt = Max(1.0, ctx.Nodes.Values.Sum(static st => st.EffectiveAttempts));
            var ranked = new List<(string Name, string Fam, double Prio, bool Rec)>(n);
            var norm = (rotationCursor % n + n) % n;
            DecayCache dec = default;
            for (var i = 0; i < n; i++) {
                var nd = allNodes[i];
                if (ctx.Nodes.TryGetValue(nd.Name, out var st)) DecayNodeLocked(st, now, ref dec);
                var p = ProbePriority(st, totAtt, now) + (nd.Name == currentSelected ? 1_000_000 : 0) - (i - norm + n) % n * 0.001;
                ranked.Add((nd.Name, ProbeFamily(nd), p, st is { ConsecutiveFailures: > 0 } && st.CooldownUntil <= now));
            }
            rotationCursor = (norm + target) % n;
            ranked.Sort(static (a, b) => b.Prio.CompareTo(a.Prio));
            var picked = new List<string>(target);
            HashSet<string> pSet = new(ScOrd), fams = new(ScOrd);
            var rec = 0;
            foreach (var distinct in (ReadOnlySpan<bool>)[true, false])
                foreach (var it in ranked) {
                    if (picked.Count >= target) break;
                    if ((!force && it.Rec && rec >= 2) || (distinct && it.Name != currentSelected && !fams.Add(it.Fam))) continue;
                    if (distinct) fams.Add(it.Fam);
                    if (pSet.Add(it.Name)) {
                        picked.Add(it.Name);
                        if (it.Rec) rec++;
                    }
                }
            return picked;
        }
    }

    public void RecordHealthSignal(string nodeName, string phase, string kind, long bytes = 0, double? durationMs = null) {
        if (string.IsNullOrEmpty(nodeName)) return;
        var (now, ph) = (NowMs(), (phase ?? "tcp").ToLowerInvariant());
        lock (_gate) {
            var ctx = GetCtxLocked(now);
            var st = GetOrCreateNodeLocked(ctx, nodeName, now);
            DecayCache dec = default;
            DecayNodeLocked(st, now, ref dec);
            var sig = ph switch {
                "udp" => st.Udp, "handshake" => st.Handshake, "firstbyte" or "first-byte" => st.FirstByte, _ => st.Tcp
            };
            if (kind is "traffic" or "success" or "dialSuccess") {
                sig.LastSuccess = now;
                sig.FailureRate *= 1 - FailAlpha * 0.85;
                sig.SoftFails = Max(0, sig.SoftFails - (kind == "dialSuccess" ? 0.75 : 1.0));
                st.TrafficEvidence = Min(4, st.TrafficEvidence + (bytes > 0 ? Clamp(Log2(1 + bytes / 12e3) / 4, 0.25, 1) : 0.5));
            } else if (kind is "dialFailure" or "softFail") {
                sig.LastFailure = now;
                sig.FailureRate += (1 - sig.FailureRate) * (kind == "dialFailure" ? FailAlpha : SoftAlpha);
                sig.SoftFails = kind == "dialFailure" && ph is "tcp" or "handshake" ? Min(16, Max(3.0, sig.SoftFails + 1.0))
                    : Min(16, sig.SoftFails + (ph.StartsWith("first", Ord) ? 1.25 : 1.0));
                (st.LastConnectionFailure, st.SuccessSinceFailure) = (now, 0);
            }
            RecomputeHealth(st);
            _dirty = true;
        }
    }

    public Dictionary<string, SmartNodeQuality> GetNodeQualities() {
        var (now, res) = (NowMs(), M.D<SmartNodeQuality>());
        lock (_gate) {
            if (!_storeDoc.Contexts.TryGetValue(_ctxHash, out var ctx)) return res;
            DecayCache dec = default;
            foreach (var (name, st) in ctx.Nodes) {
                DecayNodeLocked(st, now, ref dec);
                res[name] = new() {
                    Level = ComputeStabilityLevel(st, now), DisplayDelay = st.DisplayDelay, Ewma = st.Ewma, FailureRate = st.FailureRate
                };
            }
            return res;
        }
    }

    public int GetRecommendedSweepIntervalMs(bool hasOverridePin) {
        if (hasOverridePin) return 90_000;
        var now = NowMs();
        lock (_gate)
            return _outageUntil > now ? 30_000
                : !_storeDoc.Contexts.TryGetValue(_ctxHash, out var ctx) || string.IsNullOrEmpty(ctx.Selected)
                    || !ctx.Nodes.TryGetValue(ctx.Selected, out var s) ? 60_000
                : s.ConsecutiveFailures > 0 || s.CooldownUntil > now || s.FailureRate >= 0.2
                    || s.ConnectionFailureRate >= 0.2 || s.HealthUnavailable ? 30_000
                : s.EffectiveSamples >= 4.5 && s.FailureRate < 0.05 && s.ConnectionFailureRate < 0.05
                    && s.SoftFails == 0 && s.Ewma.HasValue ? 150_000 : 60_000;
    }

    public void Flush() {
        byte[]? b;
        lock (_gate) { if (!_dirty) return; b = PrepareFlushLocked(NowMs(), true); }
        WriteFlushBytes(b);
    }

    private SmartContextEntry GetCtxLocked(long now, string? legacy = null, string? netKey = null) {
        if (_ctxHash.Length == 0) _ctxHash = Fu.Sha256Hex("dart:default:" + DefaultTestUrl)[..32];
        if (!_storeDoc.Contexts.TryGetValue(_ctxHash, out var ctx)) {
            ctx = legacy != null && _storeDoc.Contexts.Remove(legacy, out var mig) && (_dirty = true)
                ? mig : new() { SavedAt = now, NetworkKey = netKey ?? ComputeNetworkFingerprint() };
            _storeDoc.Contexts[_ctxHash] = ctx;
        }
        ctx.SavedAt = now;
        return ctx;
    }
    private static void ScaleEvidence(SmartNodeState st, double sf, double stf, double ff, bool health) {
        (st.EffectiveAttempts, st.EffectiveSamples, st.DelayM2, st.TrafficEvidence) =
            (st.EffectiveAttempts * sf, st.EffectiveSamples * sf, st.DelayM2 * sf, st.TrafficEvidence * sf);
        (st.StabilitySamples, st.FailureRate) = (st.StabilitySamples * stf, st.FailureRate * ff);
        if (!health || (st.ConnectionFailureRate == 0 && st.SoftFails == 0 && !st.HealthUnavailable)) return;
        st.Tcp.Decay(ff);
        st.Udp.Decay(ff);
        st.Handshake.Decay(ff);
        st.FirstByte.Decay(ff);
        RecomputeHealth(st);
    }
    private static void DecayNodeLocked(SmartNodeState st, long now, ref DecayCache c) {
        var last = st.LastDecay;
        if (last <= 0) { st.LastDecay = now; return; }
        var dt = now - last;
        if (dt < 1000) return;
        st.LastDecay = now;
        if (c.Last != last) (c.Last, c.Sample, c.Stab, c.Fail) = (last, Exp(dt * InvSample), Exp(dt * InvStab), Exp(dt * InvFail));
        ScaleEvidence(st, c.Sample, c.Stab, c.Fail, true);
    }
    private static void RecomputeHealth(SmartNodeState st) {
        st.ConnectionFailureRate = RobustTail(st.Tcp.FailureRate, st.Udp.FailureRate, st.Handshake.FailureRate, st.FirstByte.FailureRate, 0.4);
        double s0 = st.Tcp.SoftFails, s1 = st.Udp.SoftFails, s2 = st.Handshake.SoftFails, s3 = st.FirstByte.SoftFails;
        st.SoftFails = RobustTail(s0, s1, s2, s3, 0.5);
        int hi = (s0 >= 1.95 ? 1 : 0) + (s1 >= 1.95 ? 1 : 0) + (s2 >= 1.95 ? 1 : 0) + (s3 >= 1.95 ? 1 : 0);
        st.HealthUnavailable = s0 >= 1.95 || s2 >= 1.95 || s3 >= 1.95 || (hi >= 2 && st.SoftFails >= 1.95);
    }
    private static double RobustTail(double a, double b, double c, double d, double w) {
        if (a > b) (a, b) = (b, a);
        if (c > d) (c, d) = (d, c);
        if (a > c) (a, c) = (c, a);
        if (b > d) (b, d) = (d, b);
        if (b > c) (b, c) = (c, b);
        var m = (b + c) * 0.5;
        return m + (d - m) * w;
    }
    private IReadOnlyList<SmartProbeSample> SuppressOutageLocked(
        SmartContextEntry ctx, IReadOnlyList<SmartProbeSample> samples, long now) {
        int fresh = 0, succ = 0, hFail = 0;
        foreach (var s in samples) {
            if (!s.IsFresh) continue;
            fresh++;
            if (s.PrimaryDelayMs is > 0 || s.SecondaryDelayMs is > 0) succ++;
            else if (ctx.Nodes.TryGetValue(s.Name, out var st) && st.ConsecutiveFailures == 0 && now - st.LastSuccess <= MaxAgeMs) hFail++;
        }
        if (succ >= 2) { _outageUntil = 0; return samples; }
        if (fresh < 4 || succ > 1 || fresh - succ < fresh * 0.75 || hFail < 2) return samples;
        _outageUntil = now + 20_000;
        return [.. samples.Select(static s => s.PrimaryDelayMs is > 0 || s.SecondaryDelayMs is > 0 ? s : s with { IsFresh = false })];
    }
    private void UpdateSourceWeightsLocked(SmartContextEntry ctx, IReadOnlyList<SmartProbeSample> samples) {
        int fresh = 0, pS = 0, sS = 0;
        List<double> pInn = [], sInn = [];
        static void Track(int? d, double? ew, ref int c, List<double> l) {
            if (d is not (> 0 and var v)) return;
            c++;
            if (ew is > 0 and var e) l.Add(Abs(v - e) / Max(40.0, e));
        }
        foreach (var s in samples) {
            if (!s.IsFresh) continue;
            fresh++;
            ctx.Nodes.TryGetValue(s.Name, out var st);
            Track(s.PrimaryDelayMs, st?.PrimaryEwma, ref pS, pInn);
            Track(s.SecondaryDelayMs, st?.SecondaryEwma, ref sS, sInn);
        }
        if (fresh == 0) return;
        StepSource(ref _pAvail, ref _pStab, (double)pS / fresh, pInn);
        StepSource(ref _sAvail, ref _sStab, (double)sS / fresh, sInn);
    }
    private static void StepSource(ref double avail, ref double stab, double na, List<double> inn) {
        var ns = 1.0;
        if (inn.Count > 0) {
            var sp = CollectionsMarshal.AsSpan(inn);
            sp.Sort();
            ns = Clamp(1 / (1 + 2 * MedSorted(sp)), 0.15, 1);
        }
        var a = na * ns < avail * stab ? 0.40 : 0.12;
        (avail, stab) = (avail * (1 - a) + na * a, stab * (1 - a) + ns * a);
    }
    private static void CheckRouteShiftLocked(SmartNodeState st, int? pMs, int? sMs, long now) {
        var rc = st.RouteChange;
        if (pMs is > 0 && StepPageHinkley(rc.Primary, pMs.Value) is { } pd) (rc.PrimaryDirection, rc.PrimaryAt) = (pd, now);
        if (sMs is > 0 && StepPageHinkley(rc.Secondary, sMs.Value) is { } sd) (rc.SecondaryDirection, rc.SecondaryAt) = (sd, now);
        if (rc.PrimaryDirection is not { } dir || dir != rc.SecondaryDirection || Abs(rc.PrimaryAt - rc.SecondaryAt) > 180_000) return;
        (st.PrimaryEwma, st.SecondaryEwma, st.Ewma) = (pMs is > 0 ? pMs.Value : null, sMs is > 0 ? sMs.Value : null, null);
        st.DelayMean = st.DelayM2 = st.EffectiveSamples = 0;
        st.Jitter *= 0.25;
        rc.PrimaryDirection = rc.SecondaryDirection = null;
    }
    private static string? StepPageHinkley(RouteDetectorArm arm, double sample) {
        if (arm.Count < 6 || !arm.Mean.HasValue) {
            var m = arm.Mean ?? sample;
            var r = Clamp(sample - m, -120, 120);
            (arm.Mean, arm.Deviation) = (m + r / ++arm.Count, arm.Deviation * 0.88 + Abs(r) * 0.12);
            return null;
        }
        double sc = Max(5.0, arm.Deviation), thr = Max(45.0, sc * 5.0), allow = Max(4.0, sc * 0.25);
        double cap = Max(45.0, Min(120.0, sc * 4.0)), res = sample - arm.Mean.Value, fl = Max(allow, Max(thr * 0.75, sc * 3.0));
        arm.Positive = Max(0, arm.Positive + Min(cap, Max(0, res)) - allow);
        arm.Negative = Max(0, arm.Negative + Min(cap, Max(0, -res)) - allow);
        (arm.UpStreak, arm.DownStreak) = res > fl ? (arm.UpStreak + 1, 0) : res < -fl ? (0, arm.DownStreak + 1) : (0, 0);
        if ((arm.Positive > thr && arm.UpStreak >= 2 ? "up" : arm.Negative > thr && arm.DownStreak >= 2 ? "down" : null) is { } dir) {
            (arm.Count, arm.Mean, arm.Positive, arm.Negative, arm.UpStreak, arm.DownStreak) = (1, sample, 0, 0, 0, 0);
            return dir;
        }
        if (Abs(res) <= thr)
            (arm.Count, arm.Mean, arm.Deviation) =
                (arm.Count + 1, arm.Mean.Value * 0.95 + sample * 0.05, arm.Deviation * 0.88 + Abs(res) * 0.12);
        return null;
    }
    private double SelectionCost(SmartNodeState st, long now, double med, double spread, double failPen, double softPen) =>
        med + (st.Ewma!.Value - med) * _params.EwmaWeight + Min(st.Jitter, spread * 4.0) * _params.JitterWeight
        + (st.FailureRate + st.ConnectionFailureRate) * failPen + st.ConsecutiveFailures * _params.ConsecutiveFailurePenalty
        + st.SoftFails * softPen + Max(0, now - st.LastSuccess - StaleMs) / 60_000.0 * 10.0
        + Min(spread * 3.0, StdErr(st, Max(15.0, Min(60.0, spread * 0.5)))) * _params.SelectionRiskWeight;
    private static double StdErr(SmartNodeState st, double f) => Max(0.25, st.EffectiveSamples) is var n
        ? Sqrt(Max(f * f, Max(st.EffectiveSamples > 0.25 ? st.DelayM2 / n : 0, st.Jitter * st.Jitter)) / n) : 0;
    private double ProbePriority(SmartNodeState? st, double tot, long now) {
        if (st == null || st.Attempts == 0) return 500_000.0;
        if (st.CooldownUntil > now) return -500_000.0;
        double att = Max(0.05, st.EffectiveAttempts + st.TrafficEvidence), sc = _params.ExplorationBonusMs, lt = Log(Max(2, tot + 2));
        double nv = Min(9.0, Max(225.0, st.EffectiveSamples > 0.25 ? st.DelayM2 / st.EffectiveSamples : 225.0) / (sc * sc));
        double unc = Min(4.0 * sc, sc * Sqrt(2.0 * (1.0 + nv) * lt / att) + sc * 0.25 * lt / att);
        double stale = st.LastSuccess > 0 ? Min(sc, Max(0, now - st.LastSuccess - StaleMs) / 60_000.0 * 12.0) : sc;
        return unc + stale + (st.ConsecutiveFailures > 0 && st.CooldownUntil <= now ? sc * 0.5 : 0.0)
            - (st.ConsecutiveFailures * sc + st.FailureRate * 2.0 * sc);
    }
    public static string ComputeStabilityLevel(SmartNodeState st, long now) {
        if (st.CooldownUntil > now || st.ConsecutiveFailures > 0 || st.HealthUnavailable) return "unavailable";
        if (st.StabilitySamples < 0.5 || !st.Ewma.HasValue) return "unknown";
        if (st.StabilitySamples < 4.5) return "probing";
        var rf = (st.LastFailure > 0 && now - st.LastFailure <= HoldMs)
            || (st.LastConnectionFailure > 0 && now - st.LastConnectionFailure <= HoldMs);
        if (rf && st.SuccessSinceFailure < 3) return "bad";
        if (rf && (st.SuccessSinceFailure < 6 || st.FailureRate >= 0.08)) return "mid";
        var jr = Max(st.Jitter, st.PeakJitter) / Max(20.0, st.Ewma.Value);
        return jr > 0.40 || st.FailureRate >= 0.28 || st.ConnectionFailureRate >= 0.28 ? "bad"
            : jr > 0.20 || st.FailureRate >= 0.12 || st.ConnectionFailureRate >= 0.12 || rf ? "mid" : "good";
    }
    private static string ProbeFamily(ProxyNode n) => (n.Server ?? "").Trim().ToLowerInvariant() is not { Length: > 0 } h
        ? $"node:{n.Name}"
        : $"{(n.Type.ToLowerInvariant() switch {
            "hysteria" or "hysteria2" or "tuic" or "wireguard" => "udp",
            "halo" => (n.Network ?? "").Trim().ToLowerInvariant() switch { "quic" or "h3" => "udp", "tcp" or "h2" => "tcp", _ => "dual" },
            _ => "tcp" })}:{h}";
    private static void ReconcileIdentitiesLocked(SmartContextEntry ctx, IReadOnlyList<ProxyNode> nodes) {
        var byId = M.D<SmartNodeState>();
        foreach (var s in ctx.Nodes.Values) if (s.Identity.Length > 0) byId.TryAdd(s.Identity, s);
        var (occ, nextIds, active) = (M.D<int>(), M.D<string>(), new HashSet<string>(ScOrd));
        foreach (var nd in nodes) {
            active.Add(nd.Name);
            var b = nd.ProviderName is { Length: > 0 } pn ? $"proxy-provider:{pn}:{nd.Name}" : Fingerprints.NodeFingerprint(nd);
            var id = (occ[b] = occ.GetValueOrDefault(b) + 1) is var c && c == 1 ? b : $"{b}:{c}";
            nextIds[nd.Name] = id;
            if (!ctx.Nodes.ContainsKey(nd.Name) && byId.TryGetValue(id, out var mig)) ctx.Nodes[nd.Name] = mig.Clone();
            if (ctx.Nodes.TryGetValue(nd.Name, out var ex)) ex.Identity = id;
        }
        if (active.Count > 0) foreach (var k in ctx.Nodes.Keys.Where(k => !active.Contains(k)).ToList()) ctx.Nodes.Remove(k);
        ctx.Identities = nextIds;
    }
    private static Dictionary<string, SmartNodeState> CloneMap(IEnumerable<KeyValuePair<string, SmartNodeState>> src) =>
        src.ToDictionary(static kv => kv.Key, static kv => kv.Value.Clone(), ScOrd);
    private static void TransitionNetworkLocked(SmartContextEntry ctx, string nextNetKey, long now) {
        var nc = ctx.NetworkContexts;
        if (ctx.NetworkKey.Length > 0 && ctx.Nodes.Count > 0) {
            nc[ctx.NetworkKey] = new() { SavedAt = now, Selected = ctx.Selected, Nodes = CloneMap(ctx.Nodes.Take(256)) };
            while (nc.Count > 3) nc.Remove(nc.OrderBy(static kv => kv.Value.SavedAt).First().Key);
        }
        (ctx.NetworkKey, ctx.SelectedAt) = (nextNetKey, 0);
        if (nc.TryGetValue(nextNetKey, out var saved) && now - saved.SavedAt <= 7L * 86400 * 1000) {
            (ctx.Nodes, ctx.Selected) = (CloneMap(saved.Nodes), saved.Selected);
        } else {
            foreach (var st in ctx.Nodes.Values) { ScaleEvidence(st, 0.25, 0.25, 0.25, false); st.CooldownUntil = st.ConsecutiveFailures = 0; }
        }
    }
    public static string ComputeNetworkFingerprint() {
        var nowMs = Environment.TickCount64;
        lock (NetFpLock) {
            if (!_netChangeSub && (_netChangeSub = true))
                Try(static () => NetworkChange.NetworkAddressChanged += static (_, _) => {
                    lock (NetFpLock) _netFpUntil = 0;
                });
            if (_cachedNetFp != null && nowMs < _netFpUntil) return _cachedNetFp;
        }
        var computed = Try(static () => {
            List<string> parts = [], v4 = [], v6 = [];
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()) {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback
                    || TunnelNicRegex().IsMatch(nic.Name) || TunnelNicRegex().IsMatch(nic.Description)) continue;
                var mac = nic.GetPhysicalAddress().ToString();
                v4.Clear();
                v6.Clear();
                foreach (var u in nic.GetIPProperties().UnicastAddresses)
                    if (u.Address.AddressFamily == AddressFamily.InterNetwork && !u.Address.ToString().StartsWith("169.254.", Ord))
                        v4.Add($"{nic.Name}|{mac}|ipv4|{u.Address}");
                    else if (u.Address.AddressFamily == AddressFamily.InterNetworkV6 && !u.Address.IsIPv6LinkLocal)
                        v6.Add($"{nic.Name}|{mac}|ipv6|{u.Address}");
                parts.AddRange(v4.Count > 0 ? v4 : v6);
            }
            parts.Sort(ScOrd);
            return string.Join(';', parts);
        }, "default-network");
        lock (NetFpLock) (_cachedNetFp, _netFpUntil) = (computed, nowMs + 3_000);
        return computed;
    }
    private byte[] SerializeStore() => JsonSerializer.SerializeToUtf8Bytes(_storeDoc, Jc.Compact.SmartStoreDocument);
    private bool EvictOldestContextLocked() => _storeDoc.Contexts.Where(kv => kv.Key != _ctxHash)
        .OrderBy(static kv => kv.Value.SavedAt).FirstOrDefault().Key is { } k && _storeDoc.Contexts.Remove(k);
    private void PruneContextsLocked() { while (_storeDoc.Contexts.Count > MaxContexts && EvictOldestContextLocked()) { } }
    private static void RemoveNulls<T>(Dictionary<string, T> map) where T : class {
        foreach (var k in map.Where(static kv => kv.Value == null).Select(static kv => kv.Key).ToList()) map.Remove(k);
    }
    private void LoadFromDisk() {
        try {
            if (!File.Exists(_stateFilePath) || new FileInfo(_stateFilePath).Length is 0 or > MaxFileBytes * 2) return;
            var raw = File.ReadAllBytes(_stateFilePath);
            if (raw.AsSpan().IndexOf("\"version\""u8) < 0 || raw.AsSpan().IndexOf("\"contexts\""u8) < 0
                || JsonSerializer.Deserialize(raw, Jc.Default.SmartStoreDocument) is not { Version: 1 } doc) {
                ResetDisk();
                return;
            }
            RemoveNulls(doc.Contexts);
            foreach (var c in doc.Contexts.Values) {
                RemoveNulls(c.Nodes);
                RemoveNulls(c.NetworkContexts);
                foreach (var s in c.NetworkContexts.Values) RemoveNulls(s.Nodes);
            }
            _storeDoc = doc;
        } catch { ResetDisk(); }
    }
    private void ResetDisk() => Try(() => {
        _storeDoc = new();
        var bak = _stateFilePath + ".legacy.bak";
        if (File.Exists(_stateFilePath) && !File.Exists(bak)) File.Copy(_stateFilePath, bak, false);
        Fu.WriteBytesAtomic(_stateFilePath, SerializeStore());
    });
    private byte[]? PrepareFlushLocked(long now, bool force) => !force && now - _lastSavedAt < 60_000 ? null : Try<byte[]?>(() => {
        PruneContextsLocked();
        var bytes = SerializeStore();
        while (bytes.Length > MaxFileBytes && _storeDoc.Contexts.Count > 1 && EvictOldestContextLocked()) bytes = SerializeStore();
        (_lastSavedAt, _dirty) = (now, false);
        return bytes.Length <= MaxFileBytes ? bytes : null;
    });
    private void WriteFlushBytes(byte[]? b) { if (b != null) lock (_flushLock) Try(() => Fu.WriteBytesAtomic(_stateFilePath, b)); }
}
