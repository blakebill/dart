namespace Dart.Core.Runtime;

/// <summary>
/// Stateful selector with sliding delay cache and hysteresis for the managed <c>♻️ Auto</c> group.
/// Ensures the currently active node is always probed alongside each rotating batch and prevents
/// flapping across nodes unless the current node fails or a challenger is meaningfully faster.
/// </summary>
public sealed class AutoNodeSelector
{
    public const int DefaultSwitchToleranceMs = 30;
    public const double DefaultSwitchToleranceRatio = 0.15;
    public const long DefaultSampleTtlMs = 300_000;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (int? DelayMs, long ObservedAtMs)> _samples = new(StringComparer.Ordinal);
    private int _cursor;

    public void Reset()
    {
        lock (_gate)
        {
            _samples.Clear();
            _cursor = 0;
        }
    }

    public List<string> BuildProbeBatch(
        IReadOnlyList<string> routableNodes,
        string? currentNode,
        string? pinnedNode,
        bool forceAll)
    {
        if (routableNodes.Count == 0)
            return [];

        var batchSize = forceAll || routableNodes.Count <= 16
            ? routableNodes.Count
            : Math.Max(16, (int)Math.Ceiling(routableNodes.Count / 10.0));

        var batch = new List<string>(batchSize + 2);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var nodeSet = new HashSet<string>(routableNodes, StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(currentNode) && nodeSet.Contains(currentNode) && seen.Add(currentNode))
            batch.Add(currentNode);

        if (!string.IsNullOrWhiteSpace(pinnedNode) && nodeSet.Contains(pinnedNode) && seen.Add(pinnedNode))
            batch.Add(pinnedNode);

        lock (_gate)
        {
            if (_cursor >= routableNodes.Count)
                _cursor = 0;

            var inspected = 0;
            while (batch.Count < batchSize && inspected < routableNodes.Count)
            {
                var candidate = routableNodes[(_cursor + inspected) % routableNodes.Count];
                inspected++;
                if (seen.Add(candidate))
                    batch.Add(candidate);
            }
            _cursor = (_cursor + Math.Max(1, inspected)) % routableNodes.Count;
        }

        return batch;
    }

    public void RecordSamples(IEnumerable<(string Name, int? Delay)> samples, long nowMs)
    {
        lock (_gate)
        {
            foreach (var (name, delay) in samples)
            {
                if (!string.IsNullOrWhiteSpace(name))
                    _samples[name] = (delay is > 0 ? delay : null, nowMs);
            }
        }
    }

    public string? ChooseTargetNode(
        IReadOnlyList<string> routableNodes,
        string? currentNode,
        long nowMs,
        int toleranceMs = DefaultSwitchToleranceMs,
        double toleranceRatio = DefaultSwitchToleranceRatio,
        long sampleTtlMs = DefaultSampleTtlMs)
    {
        if (routableNodes.Count == 0)
            return null;

        lock (_gate)
        {
            string? bestName = null;
            var bestDelay = int.MaxValue;
            int? currentDelay = null;
            var currentInRoutable = false;

            foreach (var name in routableNodes)
            {
                var isCurrent = !string.IsNullOrEmpty(currentNode) && string.Equals(name, currentNode, StringComparison.Ordinal);
                if (isCurrent)
                    currentInRoutable = true;

                if (!_samples.TryGetValue(name, out var sample))
                    continue;
                if (nowMs - sample.ObservedAtMs > sampleTtlMs)
                    continue;

                if (isCurrent)
                    currentDelay = sample.DelayMs;

                if (sample.DelayMs is > 0 && sample.DelayMs.Value < bestDelay)
                {
                    bestDelay = sample.DelayMs.Value;
                    bestName = name;
                }
            }

            if (bestName == null)
                return null;

            // Current node missing, not in routable set, or failed its probe -> fail over immediately
            if (!currentInRoutable || currentDelay is not > 0)
                return bestName;

            if (string.Equals(bestName, currentNode, StringComparison.Ordinal))
                return currentNode;

            var requiredImprovement = Math.Max(toleranceMs, (int)Math.Round(currentDelay.Value * toleranceRatio));
            return bestDelay + requiredImprovement <= currentDelay.Value
                ? bestName
                : currentNode;
        }
    }
}
