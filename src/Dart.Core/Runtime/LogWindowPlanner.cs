using Dart.Core.Models;

namespace Dart.Core.Runtime;

public enum LogWindowSyncKind { Clear, AppendTail, PrependHead, SlideRingBuffer, FullRebind }

public readonly record struct LogWindowSlice(int WindowStart, int VisibleCount, int HiddenEarlierCount);

public readonly record struct LogWindowSyncPlan(
    LogWindowSyncKind Kind,
    int RemoveFromHeadCount = 0,
    int PrependCount = 0,
    int AppendFromOffset = 0);

/// <summary>Pure tail-windowing and incremental diff planner for the Logs view.</summary>
public static class LogWindowPlanner
{
    public static LogWindowSlice ComputeSlice(int totalCount, int visibleLimit)
    {
        if (totalCount <= 0) return new LogWindowSlice(0, 0, 0);
        var windowStart = Math.Max(0, totalCount - Math.Max(1, visibleLimit));
        return new LogWindowSlice(windowStart, totalCount - windowStart, windowStart);
    }

    public static LogWindowSyncPlan PlanSync(
        IReadOnlyList<long> currentSequences,
        IReadOnlyList<LogEntry> entries,
        int windowStart,
        int visibleCount,
        bool sameFilterAndStyle)
    {
        if (visibleCount <= 0) return new LogWindowSyncPlan(LogWindowSyncKind.Clear);

        var curCount = currentSequences.Count;
        if (!sameFilterAndStyle || curCount == 0) return new LogWindowSyncPlan(LogWindowSyncKind.FullRebind);

        var curFirstSeq = currentSequences[0];
        var curLastSeq = currentSequences[^1];
        var newFirstSeq = entries[windowStart].Sequence;
        var newLastSeq = entries[windowStart + visibleCount - 1].Sequence;

        // Fast path 1: pure tail append
        if (visibleCount >= curCount && curFirstSeq == newFirstSeq && curLastSeq == entries[windowStart + curCount - 1].Sequence)
            return new LogWindowSyncPlan(LogWindowSyncKind.AppendTail, AppendFromOffset: curCount);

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
            for (var shift = 1; shift < curCount; shift++)
            {
                if (currentSequences[shift] != newFirstSeq) continue;
                var overlap = curCount - shift;
                if (overlap <= visibleCount && curLastSeq == entries[windowStart + overlap - 1].Sequence)
                    return new LogWindowSyncPlan(LogWindowSyncKind.SlideRingBuffer, RemoveFromHeadCount: shift, AppendFromOffset: overlap);
                break;
            }
        }

        return new LogWindowSyncPlan(LogWindowSyncKind.FullRebind);
    }
}
