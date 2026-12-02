using System.Collections.Concurrent;

namespace Dart.Core.Runtime;

/// <summary>
/// Thrown when an in-flight or queued operation on a coordinator lane is cancelled because a newer
/// request superseded it. Callers (such as UI event handlers) should treat this as a benign
/// cancellation rather than surfacing an error alert.
/// </summary>
public sealed class OperationSupersededException : OperationCanceledException
{
    public string Lane { get; }

    public OperationSupersededException(string lane, CancellationToken token = default)
        : base($"Operation on lane '{lane}' was superseded by a newer request.", token)
    {
        Lane = lane;
    }

    public OperationSupersededException(string lane, Exception innerException, CancellationToken token = default)
        : base($"Operation on lane '{lane}' was superseded by a newer request.", innerException, token)
    {
        Lane = lane;
    }
}

/// <summary>
/// Native .NET 9/10 lane-based async operation coordinator built on <see cref="SemaphoreSlim"/>,
/// <see cref="Lock"/>, and linked <see cref="CancellationTokenSource"/> (<c>CancelAsync()</c>).
///
/// Guarantees per-lane mutual exclusion while allowing newer requests (e.g. rapid node switches,
/// TUN toggles, profile switches, or stop/shutdown) to gracefully cancel an in-flight superseded
/// operation in milliseconds without blocking the caller or UI thread.
/// </summary>
public sealed class OperationCoordinator : IDisposable
{
    internal sealed class CtsSlot : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _cts = new();
        private bool _disposed;

        public CancellationToken Token => _cts.Token;
        public bool IsCancellationRequested => _cts.IsCancellationRequested;

        public Task TryCancelAsync()
        {
            lock (_gate)
            {
                if (_disposed || _cts.IsCancellationRequested)
                    return Task.CompletedTask;
                try
                {
                    return _cts.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                    return Task.CompletedTask;
                }
            }
        }

        public void TryCancelSync()
        {
            lock (_gate)
            {
                if (_disposed || _cts.IsCancellationRequested)
                    return;
                try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _cts.Dispose();
            }
        }
    }

    internal sealed class LaneState : IDisposable
    {
        public readonly Lock Gate = new();
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public readonly List<CtsSlot> ActiveSlots = [];
        public int PendingCount;

        public List<CtsSlot> DetachAllSlots()
        {
            lock (Gate)
            {
                if (ActiveSlots.Count == 0)
                    return [];
                var copy = ActiveSlots.ToList();
                ActiveSlots.Clear();
                return copy;
            }
        }

        public void Dispose()
        {
            var slots = DetachAllSlots();
            foreach (var slot in slots)
                slot.TryCancelSync();
            Semaphore.Dispose();
        }
    }

    public sealed class ExclusiveLaneGuard : IDisposable
    {
        private readonly LaneState _state;
        private readonly CtsSlot _slot;
        private readonly CancellationTokenSource _linkedCts;
        private int _released;

        internal ExclusiveLaneGuard(LaneState state, CtsSlot slot, CancellationTokenSource linkedCts)
        {
            _state = state;
            _slot = slot;
            _linkedCts = linkedCts;
        }

        public CancellationToken Token => _linkedCts.Token;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            try { _state.Semaphore.Release(); } catch (ObjectDisposedException) { }
            lock (_state.Gate)
                _state.ActiveSlots.Remove(_slot);
            _linkedCts.Dispose();
            _slot.Dispose();
            Interlocked.Decrement(ref _state.PendingCount);
        }
    }

    private readonly ConcurrentDictionary<string, LaneState> _lanes = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdownCts = new();
    private volatile bool _disposed;

    public CancellationToken ShutdownToken => _shutdownCts.Token;

    public bool IsLaneBusy(string lane) =>
        _lanes.TryGetValue(lane, out var state) && Volatile.Read(ref state.PendingCount) > 0;

    /// <summary>
    /// Cancels any currently running or queued operation on <paramref name="lane"/> without waiting.
    /// </summary>
    public async Task CancelLaneAsync(string lane)
    {
        if (!_lanes.TryGetValue(lane, out var state))
            return;

        var slots = state.DetachAllSlots();
        foreach (var prev in slots)
            await prev.TryCancelAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Signals shutdown across all lanes asynchronously so any cancellable in-flight work exits immediately.
    /// </summary>
    public async Task BeginShutdownAsync()
    {
        if (_disposed) return;
        try { await _shutdownCts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
        foreach (var state in _lanes.Values)
        {
            var slots = state.DetachAllSlots();
            foreach (var prev in slots)
                await prev.TryCancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Superseding (Last-Write-Wins) execution on <paramref name="lane"/>: cancels any in-flight or queued
    /// operation on the same lane before acquiring exclusive access and executing <paramref name="work"/>.
    /// </summary>
    public Task<T> RunLatestAsync<T>(
        string lane,
        Func<CancellationToken, Task<T>> work,
        CancellationToken ct = default) =>
        RunCoreAsync(lane, work, cancelInFlight: true, linkShutdown: true, ct);

    public Task RunLatestAsync(
        string lane,
        Func<CancellationToken, Task> work,
        CancellationToken ct = default) =>
        RunCoreAsync<int>(lane, async token => { await work(token).ConfigureAwait(false); return 0; }, cancelInFlight: true, linkShutdown: true, ct);

    /// <summary>
    /// Exclusive serialized execution on <paramref name="lane"/>. Optionally cancels any in-flight
    /// superseding work (e.g. when stopping/shutting down or committing a core/geodata update) and can
    /// opt out of shutdown cancellation for teardown operations.
    /// </summary>
    public Task<T> RunExclusiveAsync<T>(
        string lane,
        Func<CancellationToken, Task<T>> work,
        bool cancelInFlight = false,
        bool linkShutdown = true,
        CancellationToken ct = default) =>
        RunCoreAsync(lane, work, cancelInFlight, linkShutdown, ct);

    public Task RunExclusiveAsync(
        string lane,
        Func<CancellationToken, Task> work,
        bool cancelInFlight = false,
        bool linkShutdown = true,
        CancellationToken ct = default) =>
        RunCoreAsync<int>(lane, async token => { await work(token).ConfigureAwait(false); return 0; }, cancelInFlight, linkShutdown, ct);

    /// <summary>
    /// Acquires exclusive ownership of <paramref name="lane"/> as a disposable scope (useful for
    /// multi-phase operations like download-then-commit or bounded-timeout shutdown).
    /// Returns <c>null</c> only when a finite <paramref name="timeoutMs"/> elapses before acquisition.
    /// </summary>
    public async Task<IDisposable?> AcquireExclusiveGuardAsync(
        string lane,
        bool cancelInFlight = false,
        int timeoutMs = Timeout.Infinite,
        CancellationToken ct = default) =>
        await AcquireCancellableGuardAsync(lane, cancelInFlight, timeoutMs, ct).ConfigureAwait(false);

    /// <summary>
    /// Acquires exclusive ownership of <paramref name="lane"/> with a lane-registered cancellation token
    /// so <see cref="CancelLaneAsync"/>, <see cref="BeginShutdownAsync"/>, or superseding work cancels the guard holder.
    /// </summary>
    public async Task<ExclusiveLaneGuard?> AcquireCancellableGuardAsync(
        string lane,
        bool cancelInFlight = false,
        int timeoutMs = Timeout.Infinite,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var state = _lanes.GetOrAdd(lane, static _ => new LaneState());
        Interlocked.Increment(ref state.PendingCount);
        var mySlot = new CtsSlot();
        CancellationTokenSource? linkedCts = null;
        var acquired = false;
        try
        {
            List<CtsSlot>? prevSlots = null;
            lock (state.Gate)
            {
                if (cancelInFlight && state.ActiveSlots.Count > 0)
                {
                    prevSlots = state.ActiveSlots.ToList();
                    state.ActiveSlots.Clear();
                }
                state.ActiveSlots.Add(mySlot);
            }
            if (prevSlots != null)
            {
                foreach (var prev in prevSlots)
                    await prev.TryCancelAsync().ConfigureAwait(false);
            }

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(mySlot.Token, ct, _shutdownCts.Token);
            acquired = timeoutMs == Timeout.Infinite
                ? await WaitInfiniteAsync(state.Semaphore, linkedCts.Token).ConfigureAwait(false)
                : await state.Semaphore.WaitAsync(timeoutMs, linkedCts.Token).ConfigureAwait(false);

            if (!acquired)
            {
                lock (state.Gate)
                    state.ActiveSlots.Remove(mySlot);
                linkedCts.Dispose();
                mySlot.Dispose();
                Interlocked.Decrement(ref state.PendingCount);
                return null;
            }
            return new ExclusiveLaneGuard(state, mySlot, linkedCts);
        }
        catch
        {
            if (!acquired)
            {
                lock (state.Gate)
                    state.ActiveSlots.Remove(mySlot);
                linkedCts?.Dispose();
                mySlot.Dispose();
                Interlocked.Decrement(ref state.PendingCount);
            }
            throw;
        }
    }

    private static async Task<bool> WaitInfiniteAsync(SemaphoreSlim sem, CancellationToken ct)
    {
        await sem.WaitAsync(ct).ConfigureAwait(false);
        return true;
    }

    private async Task<T> RunCoreAsync<T>(
        string lane,
        Func<CancellationToken, Task<T>> work,
        bool cancelInFlight,
        bool linkShutdown,
        CancellationToken externalCt)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var state = _lanes.GetOrAdd(lane, static _ => new LaneState());
        Interlocked.Increment(ref state.PendingCount);

        var mySlot = new CtsSlot();
        List<CtsSlot>? prevSlots = null;
        var semaphoreAcquired = false;

        try
        {
            lock (state.Gate)
            {
                if (cancelInFlight && state.ActiveSlots.Count > 0)
                {
                    prevSlots = state.ActiveSlots.ToList();
                    state.ActiveSlots.Clear();
                }
                state.ActiveSlots.Add(mySlot);
            }

            if (prevSlots != null)
            {
                foreach (var prev in prevSlots)
                    await prev.TryCancelAsync().ConfigureAwait(false);
            }

            using var linkedCts = linkShutdown
                ? CancellationTokenSource.CreateLinkedTokenSource(mySlot.Token, externalCt, _shutdownCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(mySlot.Token, externalCt);

            try
            {
                await state.Semaphore.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                semaphoreAcquired = true;
            }
            catch (OperationCanceledException ex) when (mySlot.IsCancellationRequested && !externalCt.IsCancellationRequested && (!linkShutdown || !_shutdownCts.IsCancellationRequested))
            {
                throw new OperationSupersededException(lane, ex, mySlot.Token);
            }

            if (mySlot.IsCancellationRequested)
                throw new OperationSupersededException(lane, mySlot.Token);

            try
            {
                return await work(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (mySlot.IsCancellationRequested && !externalCt.IsCancellationRequested && (!linkShutdown || !_shutdownCts.IsCancellationRequested))
            {
                throw new OperationSupersededException(lane, ex, mySlot.Token);
            }
        }
        finally
        {
            if (semaphoreAcquired)
            {
                try { state.Semaphore.Release(); } catch (ObjectDisposedException) { }
            }

            lock (state.Gate)
                state.ActiveSlots.Remove(mySlot);

            mySlot.Dispose();
            Interlocked.Decrement(ref state.PendingCount);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _shutdownCts.Cancel(); } catch { }
        foreach (var state in _lanes.Values)
            state.Dispose();
        _lanes.Clear();
        _shutdownCts.Dispose();
    }
}
