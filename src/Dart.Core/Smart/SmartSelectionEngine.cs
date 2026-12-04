using System.Buffers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using Dart.Core.Serialization;
using Dart.Core.Storage;

namespace Dart.Core.Smart;

public sealed class SmartStoreDocument
{
    public int Version { get; set; } = 1;
    public Dictionary<string, SmartContextEntry> Contexts { get; set; } = new(StringComparer.Ordinal);
}

public sealed class SmartContextEntry
{
    public long SavedAt { get; set; }
    public string NetworkKey { get; set; } = "";
    public string? Selected { get; set; }
    public long SelectedAt { get; set; }
    public Dictionary<string, string> Identities { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, SmartNodeState> Nodes { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, SmartNetworkSnapshot> NetworkContexts { get; set; } = new(StringComparer.Ordinal);
}

public sealed class SmartNetworkSnapshot
{
    public long SavedAt { get; set; }
    public string? Selected { get; set; }
    public Dictionary<string, SmartNodeState> Nodes { get; set; } = new(StringComparer.Ordinal);
}

public sealed class SmartHealthSignal
{
    public double FailureRate { get; set; }
    public double SoftFails { get; set; }
    public int Samples { get; set; }
    public int Successes { get; set; }
    public int Failures { get; set; }
    public long LastSuccess { get; set; }
    public long LastFailure { get; set; }
    public double? DurationEwma { get; set; }

    public SmartHealthSignal Clone() => new()
    {
        FailureRate = FailureRate,
        SoftFails = SoftFails,
        Samples = Samples,
        Successes = Successes,
        Failures = Failures,
        LastSuccess = LastSuccess,
        LastFailure = LastFailure,
        DurationEwma = DurationEwma
    };
}

public sealed class RouteDetectorArm
{
    public int Count { get; set; }
    public double? Mean { get; set; }
    public double Deviation { get; set; }
    public double Positive { get; set; }
    public double Negative { get; set; }
    public int UpStreak { get; set; }
    public int DownStreak { get; set; }
    public int Changes { get; set; }
    public long LastChangeAt { get; set; }
    public string? LastDirection { get; set; }

    public RouteDetectorArm Clone() => new()
    {
        Count = Count,
        Mean = Mean,
        Deviation = Deviation,
        Positive = Positive,
        Negative = Negative,
        UpStreak = UpStreak,
        DownStreak = DownStreak,
        Changes = Changes,
        LastChangeAt = LastChangeAt,
        LastDirection = LastDirection
    };
}

public sealed class RouteChangeState
{
    public RouteDetectorArm Primary { get; set; } = new();
    public RouteDetectorArm Secondary { get; set; } = new();
    public string? PrimaryDirection { get; set; }
    public long PrimaryAt { get; set; }
    public string? SecondaryDirection { get; set; }
    public long SecondaryAt { get; set; }

    public RouteChangeState Clone() => new()
    {
        Primary = Primary.Clone(),
        Secondary = Secondary.Clone(),
        PrimaryDirection = PrimaryDirection,
        PrimaryAt = PrimaryAt,
        SecondaryDirection = SecondaryDirection,
        SecondaryAt = SecondaryAt
    };
}

public sealed class SmartNodeState
{
    public string Identity { get; set; } = "";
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
    public long LastTraffic { get; set; }
    public long TrafficBytes { get; set; }
    public double TrafficEvidence { get; set; }
    public double SoftFails { get; set; }
    public bool HealthUnavailable { get; set; }
    public double ConnectionFailureRate { get; set; }
    public long LastConnectionFailure { get; set; }
    public int ConnectionSuccesses { get; set; }
    public int? DisplayDelay { get; set; }
    public long LastDisplayDelay { get; set; }
    public long LastDecay { get; set; }

    public SmartHealthSignal Tcp { get; set; } = new();
    public SmartHealthSignal Udp { get; set; } = new();
    public SmartHealthSignal Handshake { get; set; } = new();
    public SmartHealthSignal FirstByte { get; set; } = new();
    public RouteChangeState RouteChange { get; set; } = new();

    public SmartNodeState Clone() => new()
    {
        Identity = Identity,
        Attempts = Attempts,
        EffectiveAttempts = EffectiveAttempts,
        Samples = Samples,
        EffectiveSamples = EffectiveSamples,
        StabilitySamples = StabilitySamples,
        PrimaryEwma = PrimaryEwma,
        SecondaryEwma = SecondaryEwma,
        Ewma = Ewma,
        DelayMean = DelayMean,
        DelayM2 = DelayM2,
        Jitter = Jitter,
        PeakJitter = PeakJitter,
        FailureRate = FailureRate,
        ConsecutiveFailures = ConsecutiveFailures,
        CooldownUntil = CooldownUntil,
        LastSeen = LastSeen,
        LastSuccess = LastSuccess,
        LastFailure = LastFailure,
        SuccessSinceFailure = SuccessSinceFailure,
        LastTraffic = LastTraffic,
        TrafficBytes = TrafficBytes,
        TrafficEvidence = TrafficEvidence,
        SoftFails = SoftFails,
        HealthUnavailable = HealthUnavailable,
        ConnectionFailureRate = ConnectionFailureRate,
        LastConnectionFailure = LastConnectionFailure,
        ConnectionSuccesses = ConnectionSuccesses,
        DisplayDelay = DisplayDelay,
        LastDisplayDelay = LastDisplayDelay,
        LastDecay = LastDecay,
        Tcp = Tcp.Clone(),
        Udp = Udp.Clone(),
        Handshake = Handshake.Clone(),
        FirstByte = FirstByte.Clone(),
        RouteChange = RouteChange.Clone()
    };
}

public readonly record struct SmartProbeSample(
    string Name,
    int? PrimaryDelayMs,
    int? SecondaryDelayMs,
    bool IsFresh = true);

public sealed record SmartModeParameters(
    double EwmaWeight,
    double JitterWeight,
    double FailurePenalty,
    double ConsecutiveFailurePenalty,
    double ExplorationBonusMs,
    double SelectionRiskWeight,
    double SwitchConfidenceZ,
    double SwitchThresholdMs,
    double SwitchThresholdRatio,
    int SwitchConfirmRounds,
    long MinDwellMs,
    long FailedDwellMs)
{
    public static SmartModeParameters ForMode(string? mode) => (mode ?? "balanced").ToLowerInvariant() switch
    {
        "latency" => new(0.80, 0.65, 950, 280, 120, 0.20, 0.84, 12, 0.05, 1, 45_000, 4_000),
        "stable" => new(0.50, 1.20, 1200, 360, 45, 0.55, 1.64, 45, 0.18, 3, 300_000, 8_000),
        _ => new(0.62, 0.90, 950, 280, 90, 0.35, 0.90, 25, 0.10, 2, 120_000, 8_000)
    };
}

public sealed partial class SmartSelectionEngine
{
    private const double Alpha = 0.30;
    private const double FailureAlpha = 0.25;
    private const double SoftFailAlpha = 0.18;
    private const double SampleHalfLifeMs = 900_000;
    private const double StabilitySampleHalfLifeMs = 21_600_000;
    private const double FailureHalfLifeMs = 480_000;
    private const long StaleAfterMs = 180_000;
    private const long MaxSampleAgeMs = 900_000;
    private const long CooldownBaseMs = 30_000;
    private const long CooldownMaxMs = 300_000;
    private const long StabilityFailHoldMs = 180_000;
    private const int MaxStoredContexts = 8;
    private const int MaxFileBytes = 4 * 1024 * 1024;

    private readonly string _stateFilePath;
    private readonly Lock _gate = new();
    private readonly Lock _flushIoLock = new();
    private SmartStoreDocument _storeDoc = new();
    private string _currentContextHash = "";
    private SmartModeParameters _params = SmartModeParameters.ForMode("balanced");

    private double _primaryAvail = 1.0, _primaryStab = 1.0;
    private double _secondaryAvail = 1.0, _secondaryStab = 1.0;
    private long _globalOutageUntil;
    private string? _pendingChallenger;
    private int _pendingConfirmCount;
    private bool _dirty;
    private long _lastSavedAt;

    [GeneratedRegex(@"(^|[\s_-])(dart|tun\d*|meta|sing-tun|wintun)([\s_-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex TunnelNicRegex();

    public SmartSelectionEngine(string rootDirectory)
    {
        _stateFilePath = Path.Combine(rootDirectory, "smart-model-state.json");
        LoadFromDisk();
    }

    public void SetMode(string mode)
    {
        lock (_gate) _params = SmartModeParameters.ForMode(mode);
    }

    public void ActivateContext(string activeProfileId, string testUrl, IReadOnlyList<ProxyNode> nodes)
    {
        var contextKey = $"dart:{activeProfileId}:{testUrl}";
        var hash = FileUtils.Sha256Hex(contextKey)[..32];
        var legacyHash = FileUtils.Sha256Hex($"mihomo:{activeProfileId}:{testUrl}")[..32];
        var netKey = ComputeNetworkFingerprint();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (_gate)
        {
            _currentContextHash = hash;
            if (!_storeDoc.Contexts.TryGetValue(hash, out var ctx))
            {
                if (_storeDoc.Contexts.Remove(legacyHash, out var migrated))
                {
                    ctx = migrated;
                    _dirty = true;
                }
                else
                {
                    ctx = new SmartContextEntry
                    {
                        SavedAt = now,
                        NetworkKey = netKey
                    };
                }
                _storeDoc.Contexts[hash] = ctx;
            }
            ctx.SavedAt = now;

            if (!string.Equals(ctx.NetworkKey, netKey, StringComparison.Ordinal) && !string.IsNullOrEmpty(netKey))
                TransitionNetworkLocked(ctx, netKey, now);

            ReconcileIdentitiesLocked(ctx, nodes);
            PruneContextsLocked();
        }
    }

    public void RecordSweep(IReadOnlyList<SmartProbeSample> samples, long? nowOverride = null)
    {
        if (samples.Count == 0) return;
        var now = nowOverride ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        byte[]? bytesToFlush;
        lock (_gate)
        {
            var ctx = GetCurrentContextLocked(now);
            var adjusted = SuppressCorrelatedOutageLocked(ctx, samples, now);
            UpdateProbeSourceWeightsLocked(ctx, adjusted);

            var (wPrimary, wSecondary) = EffectiveWeightsLocked();
            foreach (var sample in adjusted)
            {
                if (!ctx.Nodes.TryGetValue(sample.Name, out var state))
                {
                    state = new SmartNodeState { LastDecay = now };
                    ctx.Nodes[sample.Name] = state;
                }
                DecayNodeLocked(state, now);
                state.LastSeen = now;

                if (!sample.IsFresh) continue;

                state.Attempts++;
                state.EffectiveAttempts = Math.Min(1000, state.EffectiveAttempts + 1);

                var pValid = sample.PrimaryDelayMs is > 0 and <= 120_000;
                var sValid = sample.SecondaryDelayMs is > 0 and <= 120_000;

                if (pValid || sValid)
                {
                    CheckRouteShiftAndRebaseLocked(state, sample.PrimaryDelayMs, sample.SecondaryDelayMs, now);

                    if (pValid)
                        state.PrimaryEwma = state.PrimaryEwma.HasValue
                            ? state.PrimaryEwma.Value * (1 - Alpha) + sample.PrimaryDelayMs!.Value * Alpha
                            : sample.PrimaryDelayMs!.Value;
                    if (sValid)
                        state.SecondaryEwma = state.SecondaryEwma.HasValue
                            ? state.SecondaryEwma.Value * (1 - Alpha) + sample.SecondaryDelayMs!.Value * Alpha
                            : sample.SecondaryDelayMs!.Value;

                    double blended = (state.PrimaryEwma.HasValue, state.SecondaryEwma.HasValue) switch
                    {
                        (true, true) => state.PrimaryEwma!.Value * wPrimary + state.SecondaryEwma!.Value * wSecondary,
                        (true, false) => state.PrimaryEwma!.Value,
                        _ => state.SecondaryEwma!.Value
                    };

                    var rawDisplay = pValid ? sample.PrimaryDelayMs!.Value : sample.SecondaryDelayMs!.Value;
                    state.DisplayDelay = rawDisplay;
                    state.LastDisplayDelay = now;

                    state.Samples++;
                    state.EffectiveSamples = Math.Min(1000, state.EffectiveSamples + 1);
                    state.StabilitySamples = Math.Min(1000, state.StabilitySamples + 1);

                    var prevMean = state.EffectiveSamples <= 1.0001 ? blended : state.DelayMean;
                    var delta = blended - prevMean;
                    state.DelayMean = prevMean + delta / Math.Max(1.0, state.EffectiveSamples);
                    state.DelayM2 += delta * (blended - state.DelayMean);

                    var prevEwma = state.Ewma ?? blended;
                    state.Jitter = state.Jitter * (1 - Alpha) + Math.Abs(blended - prevEwma) * Alpha;
                    state.Ewma = prevEwma * (1 - Alpha) + blended * Alpha;
                    state.PeakJitter = Math.Max(state.Jitter, state.PeakJitter * 0.92);

                    state.FailureRate *= (1 - FailureAlpha);
                    state.ConsecutiveFailures = 0;
                    state.CooldownUntil = 0;
                    state.LastSuccess = now;
                    if (state.LastFailure > 0)
                        state.SuccessSinceFailure++;
                }
                else
                {
                    state.FailureRate += (1 - state.FailureRate) * FailureAlpha;
                    state.ConsecutiveFailures = Math.Min(16, state.ConsecutiveFailures + 1);
                    state.LastFailure = now;
                    state.SuccessSinceFailure = 0;
                    if (state.ConsecutiveFailures >= 2)
                    {
                        var exp = Math.Min(8, state.ConsecutiveFailures - 2);
                        var cd = Math.Min(CooldownMaxMs, CooldownBaseMs * (1L << exp));
                        state.CooldownUntil = now + cd;
                    }
                }
            }

            _dirty = true;
            bytesToFlush = PrepareFlushBytesLocked(now, force: false);
        }
        WritePreparedFlushBytes(bytesToFlush);
    }

    public string? ChooseBestNode(
        IReadOnlyList<string> candidateNames,
        string? currentRuntimeNode,
        HashSet<string>? freshlyMeasuredNames = null,
        long? nowOverride = null)
    {
        if (candidateNames.Count == 0) return null;
        var now = nowOverride ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (_gate)
        {
            var ctx = GetCurrentContextLocked(now);
            var candidateSet = candidateNames.ToHashSet(StringComparer.Ordinal);
            foreach (var name in candidateNames)
            {
                if (ctx.Nodes.TryGetValue(name, out var st))
                    DecayNodeLocked(st, now);
            }

            var acceptableMs = ComputeAcceptableDelayLocked(ctx, candidateNames, now);
            var (median, spread, failPenalty, softPenalty) = ComputeCohortProfileLocked(ctx, candidateNames, now);

            var scored = new List<(string Name, double Score)>();
            var usedStrictPass = true;
            foreach (var passStrict in new[] { true, false })
            {
                usedStrictPass = passStrict;
                scored.Clear();
                foreach (var name in candidateNames)
                {
                    if (!ctx.Nodes.TryGetValue(name, out var st) || IsHardUnusable(st, now))
                        continue;

                    if (passStrict)
                    {
                        if (st.Ewma!.Value >= acceptableMs || ComputeStabilityLevel(st, now) == "bad")
                            continue;
                    }

                    var cost = ComputeSelectionCost(st, now, median, spread, failPenalty, softPenalty);
                    if (!passStrict && st.Ewma!.Value >= acceptableMs)
                        cost += 2000 + (st.Ewma.Value - acceptableMs);
                    scored.Add((name, cost));
                }
                if (scored.Count > 0) break;
            }

            if (scored.Count == 0)
                return currentRuntimeNode != null && candidateSet.Contains(currentRuntimeNode)
                    ? currentRuntimeNode
                    : candidateNames[0];

            scored.Sort((a, b) => a.Score.CompareTo(b.Score));
            var (bestName, bestScore) = scored[0];

            var incumbent = !string.IsNullOrEmpty(ctx.Selected) && candidateSet.Contains(ctx.Selected)
                ? ctx.Selected
                : (!string.IsNullOrEmpty(currentRuntimeNode) && candidateSet.Contains(currentRuntimeNode) ? currentRuntimeNode : null);

            if (string.IsNullOrEmpty(incumbent) || string.Equals(incumbent, bestName, StringComparison.Ordinal))
            {
                ctx.Selected = bestName;
                if (ctx.SelectedAt <= 0) ctx.SelectedAt = now;
                _pendingChallenger = null;
                _pendingConfirmCount = 0;
                return bestName;
            }

            ctx.Nodes.TryGetValue(incumbent, out var incState);
            var incFailed = incState == null || IsHardUnusable(incState, now);
            var explicitDialFail = incState is { HealthUnavailable: true } &&
                                   Math.Max(incState.Tcp.LastFailure, incState.Handshake.LastFailure) >
                                   Math.Max(incState.Tcp.LastSuccess, incState.Handshake.LastSuccess);

            // Gate 1: Minimum Dwell
            var dwellMs = incFailed ? (explicitDialFail ? 0 : _params.FailedDwellMs) : _params.MinDwellMs;
            if (ctx.SelectedAt > 0 && now - ctx.SelectedAt < dwellMs)
                return incumbent;

            if (!incFailed && incState != null)
            {
                // Gate 2: Uncertainty-adjusted cost improvement threshold
                var incScore = ComputeSelectionCost(incState, now, median, spread, failPenalty, softPenalty);
                if (!usedStrictPass && incState.Ewma!.Value >= acceptableMs)
                    incScore += 2000 + (incState.Ewma.Value - acceptableMs);
                var bestState = ctx.Nodes[bestName];
                var seBest = StandardError(bestState, 15.0);
                var seInc = StandardError(incState, 15.0);
                var combinedSe = Math.Sqrt(seBest * seBest + seInc * seInc);
                var margin = Math.Min(180.0, Math.Min(spread * 3.0, _params.SwitchConfidenceZ * combinedSe));
                var threshold = Math.Max(_params.SwitchThresholdMs, incScore * _params.SwitchThresholdRatio) + margin;

                if (incScore <= bestScore + threshold)
                {
                    _pendingChallenger = null;
                    _pendingConfirmCount = 0;
                    return incumbent;
                }

                // Gate 3: Multi-round confirmation
                var freshHit = freshlyMeasuredNames == null || freshlyMeasuredNames.Contains(bestName);
                if (!string.Equals(_pendingChallenger, bestName, StringComparison.Ordinal))
                {
                    _pendingChallenger = bestName;
                    _pendingConfirmCount = freshHit ? 1 : 0;
                }
                else if (freshHit)
                {
                    _pendingConfirmCount++;
                }

                if (_pendingConfirmCount < _params.SwitchConfirmRounds)
                    return incumbent;
            }

            ctx.Selected = bestName;
            ctx.SelectedAt = now;
            _pendingChallenger = null;
            _pendingConfirmCount = 0;
            _dirty = true;
            return bestName;
        }
    }

    public List<string> SelectProbeBatch(
        IReadOnlyList<ProxyNode> allNodes,
        string? currentSelected,
        bool force,
        ref int rotationCursor)
    {
        var n = allNodes.Count;
        if (n <= 16)
            return allNodes.Select(x => x.Name).ToList();

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var hasCurrent = !string.IsNullOrEmpty(currentSelected) && allNodes.Any(x => x.Name == currentSelected);
        var target = force
            ? Math.Min(n, 24)
            : Math.Min(n, Math.Max(16, (int)Math.Ceiling(n / 10.0)) + (hasCurrent ? 1 : 0));

        lock (_gate)
        {
            var ctx = GetCurrentContextLocked(now);
            var totalAttempts = Math.Max(1.0, ctx.Nodes.Values.Sum(s => s.EffectiveAttempts));
            var ranked = new List<(string Name, string Family, double Priority, bool Recovering)>(n);

            var normCursor = ((rotationCursor % n) + n) % n;
            for (var i = 0; i < n; i++)
            {
                var node = allNodes[i];
                var fam = ProbeFamily(node);
                ctx.Nodes.TryGetValue(node.Name, out var st);
                if (st != null) DecayNodeLocked(st, now);

                var prio = ComputeProbePriority(st, totalAttempts, now);
                if (node.Name == currentSelected)
                    prio += 1_000_000;
                var tieOffset = ((i - normCursor + n) % n) * 0.001;
                prio -= tieOffset;
                var recovering = st is { ConsecutiveFailures: > 0 } && st.CooldownUntil <= now;
                ranked.Add((node.Name, fam, prio, recovering));
            }

            rotationCursor = (normCursor + target) % n;
            ranked.Sort((a, b) => b.Priority.CompareTo(a.Priority));

            var picked = new List<string>(target);
            var pickedSet = new HashSet<string>(StringComparer.Ordinal);
            var usedFamilies = new HashSet<string>(StringComparer.Ordinal);
            var recoveringUsed = 0;

            // Pass 1: distinct physical families
            foreach (var item in ranked)
            {
                if (picked.Count >= target) break;
                if (!force && item.Recovering && recoveringUsed >= 2) continue;
                if (item.Name != currentSelected && !usedFamilies.Add(item.Family)) continue;
                usedFamilies.Add(item.Family);
                if (pickedSet.Add(item.Name))
                {
                    picked.Add(item.Name);
                    if (item.Recovering) recoveringUsed++;
                }
            }

            // Pass 2: fill remaining slots
            foreach (var item in ranked)
            {
                if (picked.Count >= target) break;
                if (!force && item.Recovering && recoveringUsed >= 2) continue;
                if (pickedSet.Add(item.Name))
                {
                    picked.Add(item.Name);
                    if (item.Recovering) recoveringUsed++;
                }
            }

            return picked;
        }
    }

    public void RecordHealthSignal(string nodeName, string phase, string kind, long bytes = 0, double? durationMs = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_gate)
        {
            var ctx = GetCurrentContextLocked(now);
            if (!ctx.Nodes.TryGetValue(nodeName, out var st))
            {
                st = new SmartNodeState { LastDecay = now };
                ctx.Nodes[nodeName] = st;
            }
            DecayNodeLocked(st, now);

            var normPhase = phase.ToLowerInvariant();
            var sig = normPhase switch
            {
                "udp" => st.Udp,
                "handshake" => st.Handshake,
                "firstbyte" or "first-byte" => st.FirstByte,
                _ => st.Tcp
            };

            sig.Samples++;
            switch (kind)
            {
                case "traffic" or "success" or "dialSuccess":
                    sig.Successes++;
                    sig.LastSuccess = now;
                    sig.FailureRate *= (1 - FailureAlpha * 0.85);
                    sig.SoftFails = Math.Max(0, sig.SoftFails - (kind == "dialSuccess" ? 0.75 : 1.0));
                    if (durationMs is > 0)
                        sig.DurationEwma = sig.DurationEwma.HasValue
                            ? sig.DurationEwma.Value * 0.75 + durationMs.Value * 0.25
                            : durationMs.Value;
                    var ev = bytes > 0 ? Math.Clamp(Math.Log2(1 + bytes / 12000.0) / 4.0, 0.25, 1.0) : 0.5;
                    st.TrafficEvidence = Math.Min(4.0, st.TrafficEvidence + ev);
                    st.TrafficBytes += Math.Max(0, bytes);
                    st.LastTraffic = now;
                    st.ConnectionSuccesses++;
                    break;

                case "dialFailure":
                    sig.Failures++;
                    sig.LastFailure = now;
                    sig.FailureRate += (1 - sig.FailureRate) * FailureAlpha;
                    sig.SoftFails = normPhase is "tcp" or "handshake"
                        ? Math.Min(16, Math.Max(3.0, sig.SoftFails + 1.0))
                        : Math.Min(16, sig.SoftFails + (normPhase.StartsWith("first", StringComparison.Ordinal) ? 1.25 : 1.0));
                    st.LastConnectionFailure = now;
                    st.SuccessSinceFailure = 0;
                    break;

                case "softFail":
                    sig.Failures++;
                    sig.LastFailure = now;
                    sig.FailureRate += (1 - sig.FailureRate) * SoftFailAlpha;
                    sig.SoftFails = Math.Min(16, sig.SoftFails + (normPhase.StartsWith("first", StringComparison.Ordinal) ? 1.25 : 1.0));
                    st.LastConnectionFailure = now;
                    st.SuccessSinceFailure = 0;
                    break;
            }

            RecomputeAggregatedHealth(st);
            _dirty = true;
        }
    }

    public Dictionary<string, SmartNodeQuality> GetNodeQualities()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_gate)
        {
            var result = new Dictionary<string, SmartNodeQuality>(StringComparer.Ordinal);
            if (!_storeDoc.Contexts.TryGetValue(_currentContextHash, out var ctx))
                return result;

            foreach (var (name, st) in ctx.Nodes)
            {
                DecayNodeLocked(st, now);
                result[name] = new SmartNodeQuality
                {
                    Level = ComputeStabilityLevel(st, now),
                    DisplayDelay = st.DisplayDelay,
                    Ewma = st.Ewma,
                    FailureRate = st.FailureRate
                };
            }
            return result;
        }
    }

    public int GetRecommendedSweepIntervalMs(bool hasOverridePin)
    {
        if (hasOverridePin) return 90_000;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_gate)
        {
            if (_globalOutageUntil > now) return 30_000;
            if (!_storeDoc.Contexts.TryGetValue(_currentContextHash, out var ctx)) return 60_000;

            if (!string.IsNullOrEmpty(ctx.Selected) && ctx.Nodes.TryGetValue(ctx.Selected, out var sel))
            {
                if (sel.ConsecutiveFailures > 0 || sel.CooldownUntil > now || sel.FailureRate >= 0.2 ||
                    sel.ConnectionFailureRate >= 0.2 || sel.HealthUnavailable)
                {
                    return 30_000;
                }
                if (sel.EffectiveSamples >= 4.5 && sel.FailureRate < 0.05 && sel.ConnectionFailureRate < 0.05 &&
                    sel.SoftFails == 0 && sel.Ewma.HasValue)
                {
                    return 150_000;
                }
            }
            return 60_000;
        }
    }

    public void Flush()
    {
        byte[]? bytesToFlush;
        lock (_gate)
        {
            if (!_dirty) return;
            bytesToFlush = PrepareFlushBytesLocked(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), force: true);
        }
        WritePreparedFlushBytes(bytesToFlush);
    }

    // --- Internal Math & Persistence Helpers ---

    private SmartContextEntry GetCurrentContextLocked(long now)
    {
        if (string.IsNullOrEmpty(_currentContextHash))
            _currentContextHash = FileUtils.Sha256Hex("dart:default:" + AppConstants.DefaultTestUrl)[..32];

        if (!_storeDoc.Contexts.TryGetValue(_currentContextHash, out var ctx))
        {
            ctx = new SmartContextEntry { SavedAt = now, NetworkKey = ComputeNetworkFingerprint() };
            _storeDoc.Contexts[_currentContextHash] = ctx;
        }
        ctx.SavedAt = now;
        return ctx;
    }

    private static void DecayNodeLocked(SmartNodeState st, long now)
    {
        if (st.LastDecay <= 0) { st.LastDecay = now; return; }
        var elapsed = Math.Max(0, now - st.LastDecay);
        if (elapsed < 1000) return;
        st.LastDecay = now;

        var sampleFactor = Math.Pow(2.0, -elapsed / SampleHalfLifeMs);
        var stabFactor = Math.Pow(2.0, -elapsed / StabilitySampleHalfLifeMs);
        var failFactor = Math.Pow(2.0, -elapsed / FailureHalfLifeMs);

        st.EffectiveAttempts *= sampleFactor;
        st.EffectiveSamples *= sampleFactor;
        st.DelayM2 *= sampleFactor;
        st.TrafficEvidence *= sampleFactor;
        st.StabilitySamples *= stabFactor;
        st.FailureRate *= failFactor;

        st.Tcp.FailureRate *= failFactor;
        st.Tcp.SoftFails *= failFactor;
        st.Udp.FailureRate *= failFactor;
        st.Udp.SoftFails *= failFactor;
        st.Handshake.FailureRate *= failFactor;
        st.Handshake.SoftFails *= failFactor;
        st.FirstByte.FailureRate *= failFactor;
        st.FirstByte.SoftFails *= failFactor;
        RecomputeAggregatedHealth(st);
    }

    private static void RecomputeAggregatedHealth(SmartNodeState st)
    {
        Span<double> rates = [st.Tcp.FailureRate, st.Udp.FailureRate, st.Handshake.FailureRate, st.FirstByte.FailureRate];
        Span<double> softs = [st.Tcp.SoftFails, st.Udp.SoftFails, st.Handshake.SoftFails, st.FirstByte.SoftFails];
        st.ConnectionFailureRate = RobustTail(rates, 0.4);
        st.SoftFails = RobustTail(softs, 0.5);

        var hardUnavailable = st.Tcp.SoftFails >= 1.95 || st.Handshake.SoftFails >= 1.95 || st.FirstByte.SoftFails >= 1.95;
        var countHigh = (st.Tcp.SoftFails >= 1.95 ? 1 : 0) +
                        (st.Udp.SoftFails >= 1.95 ? 1 : 0) +
                        (st.Handshake.SoftFails >= 1.95 ? 1 : 0) +
                        (st.FirstByte.SoftFails >= 1.95 ? 1 : 0);
        st.HealthUnavailable = hardUnavailable || (countHigh >= 2 && st.SoftFails >= 1.95);
    }

    private static double RobustTail(Span<double> vals, double weight)
    {
        vals.Sort();
        var median = (vals[1] + vals[2]) * 0.5;
        var max = vals[3];
        return median + (max - median) * weight;
    }

    private List<SmartProbeSample> SuppressCorrelatedOutageLocked(
        SmartContextEntry ctx,
        IReadOnlyList<SmartProbeSample> samples,
        long now)
    {
        var fresh = samples.Where(s => s.IsFresh).ToList();
        var succeeded = fresh.Count(s => s.PrimaryDelayMs is > 0 || s.SecondaryDelayMs is > 0);
        if (succeeded >= 2)
        {
            _globalOutageUntil = 0;
            return [.. samples];
        }

        if (fresh.Count >= 4 && succeeded <= 1 && (fresh.Count - succeeded) >= fresh.Count * 0.75)
        {
            var prevHealthyFailed = fresh.Count(s =>
                s.PrimaryDelayMs is null or <= 0 &&
                s.SecondaryDelayMs is null or <= 0 &&
                ctx.Nodes.TryGetValue(s.Name, out var st) &&
                st.ConsecutiveFailures == 0 &&
                now - st.LastSuccess <= MaxSampleAgeMs);

            if (prevHealthyFailed >= 2)
            {
                _globalOutageUntil = now + 20_000;
                return samples.Select(s =>
                    (s.PrimaryDelayMs is > 0 || s.SecondaryDelayMs is > 0) ? s : s with { IsFresh = false }).ToList();
            }
        }
        return [.. samples];
    }

    private void UpdateProbeSourceWeightsLocked(SmartContextEntry ctx, IReadOnlyList<SmartProbeSample> samples)
    {
        var fresh = samples.Where(s => s.IsFresh).ToList();
        if (fresh.Count == 0) return;

        int pSucc = 0, sSucc = 0;
        var pInnov = new List<double>();
        var sInnov = new List<double>();

        foreach (var s in fresh)
        {
            ctx.Nodes.TryGetValue(s.Name, out var st);
            if (s.PrimaryDelayMs is > 0)
            {
                pSucc++;
                if (st?.PrimaryEwma is > 0)
                    pInnov.Add(Math.Abs(s.PrimaryDelayMs.Value - st.PrimaryEwma.Value) / Math.Max(40.0, st.PrimaryEwma.Value));
            }
            if (s.SecondaryDelayMs is > 0)
            {
                sSucc++;
                if (st?.SecondaryEwma is > 0)
                    sInnov.Add(Math.Abs(s.SecondaryDelayMs.Value - st.SecondaryEwma.Value) / Math.Max(40.0, st.SecondaryEwma.Value));
            }
        }

        UpdateSingleSourceHealth(ref _primaryAvail, ref _primaryStab, (double)pSucc / fresh.Count, pInnov);
        UpdateSingleSourceHealth(ref _secondaryAvail, ref _secondaryStab, (double)sSucc / fresh.Count, sInnov);
    }

    private static void UpdateSingleSourceHealth(ref double avail, ref double stab, double nextAvail, List<double> innov)
    {
        var nextStab = innov.Count == 0 ? 1.0 : Math.Clamp(1.0 / (1.0 + 2.0 * Median(innov)), 0.15, 1.0);
        var curHealth = avail * stab;
        var nextHealth = nextAvail * nextStab;
        var a = nextHealth < curHealth ? 0.40 : 0.12;
        avail = avail * (1 - a) + nextAvail * a;
        stab = stab * (1 - a) + nextStab * a;
    }

    private (double WPrimary, double WSecondary) EffectiveWeightsLocked()
    {
        var pScore = 0.55 * Math.Clamp(_primaryAvail * _primaryStab, 0.02, 1.0);
        var sScore = 0.45 * Math.Clamp(_secondaryAvail * _secondaryStab, 0.02, 1.0);
        var sum = pScore + sScore;
        var wp = Math.Clamp(pScore / sum, 0.12, 0.88);
        return (wp, 1.0 - wp);
    }

    private static void CheckRouteShiftAndRebaseLocked(SmartNodeState st, int? primaryMs, int? secondaryMs, long now)
    {
        var rc = st.RouteChange;
        if (primaryMs is > 0)
        {
            var dir = StepPageHinkley(rc.Primary, primaryMs.Value, now);
            if (dir != null) { rc.PrimaryDirection = dir; rc.PrimaryAt = now; }
        }
        if (secondaryMs is > 0)
        {
            var dir = StepPageHinkley(rc.Secondary, secondaryMs.Value, now);
            if (dir != null) { rc.SecondaryDirection = dir; rc.SecondaryAt = now; }
        }

        if (rc.PrimaryDirection != null &&
            rc.PrimaryDirection == rc.SecondaryDirection &&
            Math.Abs(rc.PrimaryAt - rc.SecondaryAt) <= 180_000)
        {
            // Consensus route shift: rebase node latency stats while keeping identity
            st.PrimaryEwma = primaryMs is > 0 ? primaryMs.Value : null;
            st.SecondaryEwma = secondaryMs is > 0 ? secondaryMs.Value : null;
            st.Ewma = null;
            st.DelayMean = 0;
            st.DelayM2 = 0;
            st.Jitter *= 0.25;
            st.EffectiveSamples = 0;
            rc.PrimaryDirection = null;
            rc.SecondaryDirection = null;
        }
    }

    private static string? StepPageHinkley(RouteDetectorArm arm, double sample, long now)
    {
        const double thresholdMs = 45.0;
        const double driftMs = 4.0;

        if (arm.Count < 6 || !arm.Mean.HasValue)
        {
            arm.Count++;
            var mean = arm.Mean ?? sample;
            var res = Math.Clamp(sample - mean, -120, 120);
            arm.Mean = mean + res / arm.Count;
            arm.Deviation = arm.Deviation * 0.88 + Math.Abs(res) * 0.12;
            return null;
        }

        var scale = Math.Max(5.0, arm.Deviation);
        var threshold = Math.Max(thresholdMs, scale * 5.0);
        var allowance = Math.Max(driftMs, scale * 0.25);
        var stepCap = Math.Max(thresholdMs, Math.Min(120.0, scale * 4.0));
        var residual = sample - arm.Mean.Value;

        arm.Positive = Math.Max(0, arm.Positive + Math.Min(stepCap, Math.Max(0, residual)) - allowance);
        arm.Negative = Math.Max(0, arm.Negative + Math.Min(stepCap, Math.Max(0, -residual)) - allowance);

        var dirFloor = Math.Max(allowance, Math.Max(threshold * 0.75, scale * 3.0));
        if (residual > dirFloor) { arm.UpStreak++; arm.DownStreak = 0; }
        else if (residual < -dirFloor) { arm.DownStreak++; arm.UpStreak = 0; }
        else { arm.UpStreak = 0; arm.DownStreak = 0; }

        string? fired = null;
        if (arm.Positive > threshold && arm.UpStreak >= 2) fired = "up";
        else if (arm.Negative > threshold && arm.DownStreak >= 2) fired = "down";

        if (fired != null)
        {
            arm.Count = 1;
            arm.Mean = sample;
            arm.Positive = 0;
            arm.Negative = 0;
            arm.UpStreak = 0;
            arm.DownStreak = 0;
            arm.Changes++;
            arm.LastChangeAt = now;
            arm.LastDirection = fired;
            return fired;
        }

        if (Math.Abs(residual) <= threshold)
        {
            arm.Count++;
            arm.Mean = arm.Mean.Value * 0.95 + sample * 0.05;
            arm.Deviation = arm.Deviation * 0.88 + Math.Abs(residual) * 0.12;
        }
        return null;
    }

    private static bool IsHardUnusable(SmartNodeState st, long now) =>
        !st.Ewma.HasValue ||
        now - st.LastSuccess > MaxSampleAgeMs ||
        st.CooldownUntil > now ||
        st.ConsecutiveFailures > 0 ||
        st.HealthUnavailable;

    private static double ComputeAcceptableDelayLocked(SmartContextEntry ctx, IReadOnlyList<string> names, long now)
    {
        var healthy = new List<double>();
        foreach (var name in names)
        {
            if (ctx.Nodes.TryGetValue(name, out var st) && !IsHardUnusable(st, now) && st.EffectiveSamples >= 0.5)
                healthy.Add(st.Ewma!.Value);
        }
        if (healthy.Count < 5) return 500.0;
        healthy.Sort();
        var p75 = healthy[(int)Math.Floor((healthy.Count - 1) * 0.75)];
        return Math.Clamp(Math.Round(p75 * 1.5), 400.0, 2000.0);
    }

    private (double Median, double Spread, double FailPenalty, double SoftPenalty) ComputeCohortProfileLocked(
        SmartContextEntry ctx,
        IReadOnlyList<string> names,
        long now)
    {
        var ewmas = new List<double>();
        foreach (var n in names)
        {
            if (ctx.Nodes.TryGetValue(n, out var st) && !IsHardUnusable(st, now))
                ewmas.Add(st.Ewma!.Value);
        }

        var median = ewmas.Count > 0 ? Median(ewmas) : 100.0;
        var absDevs = ewmas.Select(x => Math.Abs(x - median)).ToList();
        var mad = absDevs.Count > 0 ? Median(absDevs) : 15.0;
        var spread = Math.Max(20.0, mad * 1.4826);
        var modeFactor = Math.Clamp(_params.FailurePenalty / 950.0, 0.6, 1.6);
        var failPenalty = Math.Clamp((450.0 + median + spread * 4.0) * modeFactor, 450.0, 2000.0);
        var softPenalty = Math.Max(120.0, failPenalty * 0.24);
        return (median, spread, failPenalty, softPenalty);
    }

    private double ComputeSelectionCost(
        SmartNodeState st,
        long now,
        double median,
        double spread,
        double failPenalty,
        double softPenalty)
    {
        var varFloor = Math.Max(15.0, Math.Min(60.0, spread * 0.5));
        var se = StandardError(st, varFloor);
        var ewmaTerm = median + (st.Ewma!.Value - median) * _params.EwmaWeight;
        var staleMs = Math.Max(0, now - st.LastSuccess - StaleAfterMs);

        var baseCost = ewmaTerm
                       + Math.Min(st.Jitter, spread * 4.0) * _params.JitterWeight
                       + st.FailureRate * failPenalty
                       + st.ConnectionFailureRate * failPenalty
                       + st.ConsecutiveFailures * _params.ConsecutiveFailurePenalty
                       + st.SoftFails * softPenalty
                       + (staleMs / 60_000.0) * 10.0;

        return baseCost + Math.Min(spread * 3.0, se) * _params.SelectionRiskWeight;
    }

    private static double StandardError(SmartNodeState st, double floorMs)
    {
        var sampleVar = st.EffectiveSamples > 0.25 ? st.DelayM2 / st.EffectiveSamples : 0.0;
        var variance = Math.Max(floorMs * floorMs, Math.Max(sampleVar, st.Jitter * st.Jitter));
        return Math.Sqrt(variance / Math.Max(0.25, st.EffectiveSamples));
    }

    private double ComputeProbePriority(SmartNodeState? st, double totalAttempts, long now)
    {
        if (st == null || st.Attempts == 0) return 500_000.0;
        if (st.CooldownUntil > now) return -500_000.0;

        var attempts = Math.Max(0.05, st.EffectiveAttempts + st.TrafficEvidence);
        var scale = _params.ExplorationBonusMs;
        var logT = Math.Log(Math.Max(2.0, totalAttempts + 2.0));
        var nodeVar = Math.Max(225.0, st.EffectiveSamples > 0.25 ? st.DelayM2 / st.EffectiveSamples : 225.0);
        var normVar = Math.Min(9.0, nodeVar / (scale * scale));
        var uncertainty = Math.Min(4.0 * scale,
            scale * Math.Sqrt(2.0 * (1.0 + normVar) * logT / attempts) + scale * 0.25 * logT / attempts);

        var staleBonus = st.LastSuccess > 0 ? Math.Min(scale, Math.Max(0, now - st.LastSuccess - StaleAfterMs) / 60_000.0 * 12.0) : scale;
        var recovBonus = st.ConsecutiveFailures > 0 && st.CooldownUntil <= now ? scale * 0.5 : 0.0;
        return uncertainty + staleBonus + recovBonus - (st.ConsecutiveFailures * scale + st.FailureRate * 2.0 * scale);
    }

    public static string ComputeStabilityLevel(SmartNodeState st, long now)
    {
        if (st.CooldownUntil > now || st.ConsecutiveFailures > 0 || st.HealthUnavailable)
            return "unavailable";
        if (st.StabilitySamples < 0.5 || !st.Ewma.HasValue)
            return "unknown";
        if (st.StabilitySamples < 4.5)
            return "probing";

        var recentFail = (st.LastFailure > 0 && now - st.LastFailure <= StabilityFailHoldMs) ||
                         (st.LastConnectionFailure > 0 && now - st.LastConnectionFailure <= StabilityFailHoldMs);
        if (recentFail)
        {
            if (st.SuccessSinceFailure < 3) return "bad";
            if (st.SuccessSinceFailure < 6 || st.FailureRate >= 0.08) return "mid";
        }

        var jitterRatio = Math.Max(st.Jitter, st.PeakJitter) / Math.Max(20.0, st.Ewma.Value);
        if (jitterRatio > 0.40 || st.FailureRate >= 0.28 || st.ConnectionFailureRate >= 0.28)
            return "bad";
        if (jitterRatio > 0.20 || st.FailureRate >= 0.12 || st.ConnectionFailureRate >= 0.12 || recentFail)
            return "mid";
        return "good";
    }

    private static string ProbeFamily(ProxyNode node)
    {
        var host = (node.Server ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(host)) return $"node:{node.Name}";
        var proto = node.Type.ToLowerInvariant() is "hysteria" or "hysteria2" or "tuic" or "wireguard" ? "udp" : "tcp";
        return $"{proto}:{host}";
    }

    private static void ReconcileIdentitiesLocked(SmartContextEntry ctx, IReadOnlyList<ProxyNode> nodes)
    {
        var byIdentity = new Dictionary<string, SmartNodeState>(StringComparer.Ordinal);
        foreach (var (_, st) in ctx.Nodes)
        {
            if (!string.IsNullOrEmpty(st.Identity) && !byIdentity.ContainsKey(st.Identity))
                byIdentity[st.Identity] = st;
        }

        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var nextIdentities = new Dictionary<string, string>(StringComparer.Ordinal);
        var activeNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            activeNames.Add(node.Name);
            var baseId = !string.IsNullOrEmpty(node.ProviderName)
                ? $"proxy-provider:{node.ProviderName}:{node.Name}"
                : Fingerprints.NodeFingerprint(node);
            var occ = occurrences.GetValueOrDefault(baseId, 0) + 1;
            occurrences[baseId] = occ;
            var id = occ == 1 ? baseId : $"{baseId}:{occ}";
            nextIdentities[node.Name] = id;

            if (!ctx.Nodes.ContainsKey(node.Name) && byIdentity.TryGetValue(id, out var migrated))
            {
                ctx.Nodes[node.Name] = migrated.Clone();
            }
            if (ctx.Nodes.TryGetValue(node.Name, out var existing))
                existing.Identity = id;
        }
        // Prune removed/renamed stale node entries so deleted nodes don't bloat state or skew UCB totals
        if (activeNames.Count > 0)
        {
            var staleKeys = ctx.Nodes.Keys.Where(k => !activeNames.Contains(k)).ToList();
            foreach (var k in staleKeys)
                ctx.Nodes.Remove(k);
        }
        ctx.Identities = nextIdentities;
    }

    private static void TransitionNetworkLocked(SmartContextEntry ctx, string nextNetKey, long now)
    {
        if (!string.IsNullOrEmpty(ctx.NetworkKey) && ctx.Nodes.Count > 0)
        {
            ctx.NetworkContexts[ctx.NetworkKey] = new SmartNetworkSnapshot
            {
                SavedAt = now,
                Selected = ctx.Selected,
                Nodes = ctx.Nodes.Take(256).ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal)
            };
            while (ctx.NetworkContexts.Count > 3)
            {
                var oldest = ctx.NetworkContexts.OrderBy(kv => kv.Value.SavedAt).First().Key;
                ctx.NetworkContexts.Remove(oldest);
            }
        }

        ctx.NetworkKey = nextNetKey;
        if (ctx.NetworkContexts.TryGetValue(nextNetKey, out var saved) && now - saved.SavedAt <= 7L * 86400 * 1000)
        {
            ctx.Nodes = saved.Nodes.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal);
            ctx.Selected = saved.Selected;
        }
        else
        {
            foreach (var st in ctx.Nodes.Values)
            {
                st.EffectiveAttempts *= 0.25;
                st.EffectiveSamples *= 0.25;
                st.StabilitySamples *= 0.25;
                st.DelayM2 *= 0.25;
                st.TrafficEvidence *= 0.25;
                st.FailureRate *= 0.25;
                st.CooldownUntil = 0;
                st.ConsecutiveFailures = 0;
            }
            ctx.SelectedAt = 0;
        }
    }

    private static readonly Lock NetFpCacheLock = new();
    private static string? _cachedNetFp;
    private static long _cachedNetFpUntilMs;
    private static bool _netChangeSubscribed;

    public static string ComputeNetworkFingerprint()
    {
        var nowMs = Environment.TickCount64;
        lock (NetFpCacheLock)
        {
            if (!_netChangeSubscribed)
            {
                _netChangeSubscribed = true;
                try
                {
                    NetworkChange.NetworkAddressChanged += static (_, _) =>
                    {
                        lock (NetFpCacheLock) _cachedNetFpUntilMs = 0;
                    };
                }
                catch { }
            }
            if (_cachedNetFp != null && nowMs < _cachedNetFpUntilMs)
                return _cachedNetFp;
        }

        string computed;
        try
        {
            var parts = new List<string>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    TunnelNicRegex().IsMatch(nic.Name) ||
                    TunnelNicRegex().IsMatch(nic.Description))
                {
                    continue;
                }

                var props = nic.GetIPProperties();
                var mac = nic.GetPhysicalAddress().ToString();
                var ipv4s = props.UnicastAddresses
                    .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && !u.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    .Select(u => u.Address.ToString())
                    .ToList();

                if (ipv4s.Count > 0)
                {
                    foreach (var ip in ipv4s)
                        parts.Add($"{nic.Name}|{mac}|ipv4|{ip}");
                }
                else
                {
                    foreach (var u in props.UnicastAddresses)
                    {
                        if (u.Address.AddressFamily == AddressFamily.InterNetworkV6 && !u.Address.IsIPv6LinkLocal)
                            parts.Add($"{nic.Name}|{mac}|ipv6|{u.Address}");
                    }
                }
            }
            parts.Sort(StringComparer.Ordinal);
            computed = string.Join(';', parts);
        }
        catch
        {
            computed = "default-network";
        }

        lock (NetFpCacheLock)
        {
            _cachedNetFp = computed;
            _cachedNetFpUntilMs = nowMs + 3_000;
        }
        return computed;
    }

    private static double Median(List<double> values)
    {
        var count = values.Count;
        if (count == 0) return 0;
        if (count == 1) return values[0];

        if (count <= 64)
        {
            Span<double> buf = stackalloc double[count];
            for (var i = 0; i < count; i++) buf[i] = values[i];
            buf.Sort();
            var mid = count / 2;
            return (count & 1) == 1 ? buf[mid] : (buf[mid - 1] + buf[mid]) * 0.5;
        }

        var rented = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = rented.AsSpan(0, count);
            values.CopyTo(rented, 0);
            span.Sort();
            var mid = count / 2;
            return (count & 1) == 1 ? span[mid] : (span[mid - 1] + span[mid]) * 0.5;
        }
        finally
        {
            ArrayPool<double>.Shared.Return(rented);
        }
    }

    private void PruneContextsLocked()
    {
        while (_storeDoc.Contexts.Count > MaxStoredContexts)
        {
            var oldest = _storeDoc.Contexts
                .Where(kv => kv.Key != _currentContextHash)
                .OrderBy(kv => kv.Value.SavedAt)
                .FirstOrDefault().Key;
            if (oldest == null) break;
            _storeDoc.Contexts.Remove(oldest);
        }
    }

    private void LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_stateFilePath)) return;
            var info = new FileInfo(_stateFilePath);
            if (info.Length == 0 || info.Length > MaxFileBytes * 2) return;

            var rawBytes = File.ReadAllBytes(_stateFilePath);
            if (rawBytes.AsSpan().IndexOf("\"version\""u8) < 0 || rawBytes.AsSpan().IndexOf("\"contexts\""u8) < 0)
            {
                ResetIncompatibleStateFileOnDisk();
                return;
            }

            var doc = JsonSerializer.Deserialize(rawBytes, DartJsonContext.Default.SmartStoreDocument);
            if (doc is { Version: 1, Contexts: not null })
            {
                SanitizeLoadedDocument(doc);
                _storeDoc = doc;
            }
            else
            {
                ResetIncompatibleStateFileOnDisk();
            }
        }
        catch
        {
            ResetIncompatibleStateFileOnDisk();
        }
    }

    private static void SanitizeLoadedDocument(SmartStoreDocument doc)
    {
        var nullCtxKeys = doc.Contexts.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList();
        foreach (var k in nullCtxKeys)
            doc.Contexts.Remove(k);

        foreach (var ctx in doc.Contexts.Values)
        {
            ctx.NetworkKey ??= "";
            ctx.Identities ??= new(StringComparer.Ordinal);
            ctx.Nodes ??= new(StringComparer.Ordinal);
            ctx.NetworkContexts ??= new(StringComparer.Ordinal);

            SanitizeNodeMap(ctx.Nodes);
            var nullNetKeys = ctx.NetworkContexts.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList();
            foreach (var nk in nullNetKeys)
                ctx.NetworkContexts.Remove(nk);

            foreach (var snap in ctx.NetworkContexts.Values)
            {
                snap.Nodes ??= new(StringComparer.Ordinal);
                SanitizeNodeMap(snap.Nodes);
            }
        }
    }

    private static void SanitizeNodeMap(Dictionary<string, SmartNodeState> map)
    {
        var nullKeys = map.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList();
        foreach (var k in nullKeys)
            map.Remove(k);

        foreach (var st in map.Values)
        {
            st.Identity ??= "";
            st.Tcp ??= new();
            st.Udp ??= new();
            st.Handshake ??= new();
            st.FirstByte ??= new();
            st.RouteChange ??= new();
            st.RouteChange.Primary ??= new();
            st.RouteChange.Secondary ??= new();
        }
    }

    private void ResetIncompatibleStateFileOnDisk()
    {
        _storeDoc = new SmartStoreDocument();
        try
        {
            var bakPath = _stateFilePath + ".legacy.bak";
            if (File.Exists(_stateFilePath) && !File.Exists(bakPath))
                File.Copy(_stateFilePath, bakPath, overwrite: false);
            var cleanBytes = JsonSerializer.SerializeToUtf8Bytes(_storeDoc, DartJsonContext.Compact.SmartStoreDocument);
            FileUtils.WriteBytesAtomic(_stateFilePath, cleanBytes);
        }
        catch
        {
            // Ignore backup/reset I/O errors
        }
    }

    private byte[]? PrepareFlushBytesLocked(long now, bool force)
    {
        if (!force && now - _lastSavedAt < 60_000) return null;
        try
        {
            PruneContextsLocked();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(_storeDoc, DartJsonContext.Compact.SmartStoreDocument);
            while (bytes.Length > MaxFileBytes && _storeDoc.Contexts.Count > 1)
            {
                var victim = _storeDoc.Contexts
                    .Where(kv => kv.Key != _currentContextHash)
                    .OrderBy(kv => kv.Value.SavedAt)
                    .FirstOrDefault().Key;
                if (victim == null) break;
                _storeDoc.Contexts.Remove(victim);
                bytes = JsonSerializer.SerializeToUtf8Bytes(_storeDoc, DartJsonContext.Compact.SmartStoreDocument);
            }
            _lastSavedAt = now;
            _dirty = false;
            return bytes.Length <= MaxFileBytes ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    private void WritePreparedFlushBytes(byte[]? bytes)
    {
        if (bytes == null) return;
        lock (_flushIoLock)
        {
            try { FileUtils.WriteBytesAtomic(_stateFilePath, bytes); }
            catch { }
        }
    }
}
