using Dart.Core.Models;

namespace Dart.Core.Runtime;

public enum LogWindowSyncKind
{
    Clear,
    AppendTail,
    PrependHead,
    SlideRingBuffer,
    FullRebind
}

public readonly record struct LogWindowSlice(int WindowStart, int VisibleCount, int HiddenEarlierCount);

public readonly record struct LogWindowSyncPlan(
    LogWindowSyncKind Kind,
    int RemoveFromHeadCount = 0,
    int PrependCount = 0,
    int AppendFromOffset = 0);

/// <summary>
/// Pure tail-windowing and incremental diff planner for the Logs view.
/// Kept in <c>Dart.Core</c> so windowing and O(shift) ring-buffer rotation logic can be unit-tested headlessly.
/// </summary>
public static class LogWindowPlanner
{
    public static LogWindowSlice ComputeSlice(int totalCount, int visibleLimit)
    {
        if (totalCount <= 0)
            return new LogWindowSlice(0, 0, 0);

        var clampedLimit = Math.Max(1, visibleLimit);
        var windowStart = Math.Max(0, totalCount - clampedLimit);
        return new LogWindowSlice(windowStart, totalCount - windowStart, windowStart);
    }

    public static LogWindowSyncPlan PlanSync(
        IReadOnlyList<long> currentSequences,
        IReadOnlyList<LogEntry> entries,
        int windowStart,
        int visibleCount,
        bool sameFilterAndStyle)
    {
        if (visibleCount <= 0)
            return new LogWindowSyncPlan(LogWindowSyncKind.Clear);

        var curCount = currentSequences.Count;
        if (!sameFilterAndStyle || curCount == 0)
            return new LogWindowSyncPlan(LogWindowSyncKind.FullRebind);

        var curFirstSeq = currentSequences[0];
        var curLastSeq = currentSequences[curCount - 1];
        var newFirstSeq = entries[windowStart].Sequence;
        var newLastSeq = entries[windowStart + visibleCount - 1].Sequence;

        // Fast path 1: pure tail append
        if (visibleCount >= curCount &&
            curFirstSeq == newFirstSeq &&
            curLastSeq == entries[windowStart + curCount - 1].Sequence)
        {
            return new LogWindowSyncPlan(LogWindowSyncKind.AppendTail, AppendFromOffset: curCount);
        }

        // Fast path 2: pure head prepend (e.g., loading earlier logs)
        if (visibleCount > curCount)
        {
            var prependCount = visibleCount - curCount;
            if (curFirstSeq == entries[windowStart + prependCount].Sequence && curLastSeq == newLastSeq)
                return new LogWindowSyncPlan(LogWindowSyncKind.PrependHead, PrependCount: prependCount);
        }

        // Fast path 3: ring-buffer slide (evict shifted head rows and append tail rows)
        if (newFirstSeq > curFirstSeq && newFirstSeq <= curLastSeq)
        {
            var shift = -1;
            for (var i = 1; i < curCount; i++)
            {
                if (currentSequences[i] == newFirstSeq)
                {
                    shift = i;
                    break;
                }
            }

            if (shift > 0)
            {
                var overlap = curCount - shift;
                if (overlap <= visibleCount && curLastSeq == entries[windowStart + overlap - 1].Sequence)
                {
                    return new LogWindowSyncPlan(
                        LogWindowSyncKind.SlideRingBuffer,
                        RemoveFromHeadCount: shift,
                        AppendFromOffset: overlap);
                }
            }
        }

        return new LogWindowSyncPlan(LogWindowSyncKind.FullRebind);
    }
}
