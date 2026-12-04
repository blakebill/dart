using System.Collections.Concurrent;

namespace Dart.Core.Runtime;

/// <summary>Thrown when a coordinator lane operation is cancelled because a newer request superseded it.</summary>
public sealed class OperationSupersededException : OperationCanceledException
{
    public OperationSupersededException(string lane, CancellationToken token = default)
        : base($"Operation on lane '{lane}' was superseded by a newer request.", token) { }

    public OperationSupersededException(string lane, Exception innerException, CancellationToken token = default)
        : base($"Operation on lane '{lane}' was superseded by a newer request.", innerException, token) { }
}

/// <summary>Lane-based async operation coordinator with per-lane mutual exclusion and superseding cancellation.</summary>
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
                if (_disposed || _cts.IsCancellationRequested) return Task.CompletedTask;
                try { return _cts.CancelAsync(); } catch (ObjectDisposedException) { return Task.CompletedTask; }
            }
        }

        public void TryCancelSync()
        {
            lock (_gate)
            {
                if (_disposed || _cts.IsCancellationRequested) return;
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
                if (ActiveSlots.Count == 0) return [];
                var copy = ActiveSlots.ToList();
                ActiveSlots.Clear();
                return copy;
            }
        }

        public void Dispose()
        {
            foreach (var slot in DetachAllSlots()) slot.TryCancelSync();
            Semaphore.Dispose();
        }
    }

    public sealed class ExclusiveLaneGuard : IDisposable
    {
        private readonly LaneState _state;
        internal readonly CtsSlot Slot;
        private readonly CancellationTokenSource _linkedCts;
        private int _released;

        internal ExclusiveLaneGuard(LaneState state, CtsSlot slot, CancellationTokenSource linkedCts)
        {
            _state = state;
            Slot = slot;
            _linkedCts = linkedCts;
        }

        public CancellationToken Token => _linkedCts.Token;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            try { _state.Semaphore.Release(); } catch (ObjectDisposedException) { }
            lock (_state.Gate) _state.ActiveSlots.Remove(Slot);
            _linkedCts.Dispose();
            Slot.Dispose();
            Interlocked.Decrement(ref _state.PendingCount);
        }
    }

    private readonly ConcurrentDictionary<string, LaneState> _lanes = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdownCts = new();
    private volatile bool _disposed;

    public CancellationToken ShutdownToken => _shutdownCts.Token;

    public bool IsLaneBusy(string lane) =>
        _lanes.TryGetValue(lane, out var state) && Volatile.Read(ref state.PendingCount) > 0;

    public Task CancelLaneAsync(string lane) =>
        _lanes.TryGetValue(lane, out var state) ? CancelAllSlotsAsync(state) : Task.CompletedTask;

    public async Task BeginShutdownAsync()
    {
        if (_disposed) return;
        try { await _shutdownCts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
        foreach (var state in _lanes.Values)
            await CancelAllSlotsAsync(state).ConfigureAwait(false);
    }

    public Task<T> RunLatestAsync<T>(string lane, Func<CancellationToken, Task<T>> work, CancellationToken ct = default) =>
        RunCoreAsync(lane, work, cancelInFlight: true, linkShutdown: true, ct);

    public Task RunLatestAsync(string lane, Func<CancellationToken, Task> work, CancellationToken ct = default) =>
        RunCoreAsync<int>(lane, async token => { await work(token).ConfigureAwait(false); return 0; }, cancelInFlight: true, linkShutdown: true, ct);

    public Task RunExclusiveAsync(string lane, Func<CancellationToken, Task> work, bool cancelInFlight = false, bool linkShutdown = true, CancellationToken ct = default) =>
        RunCoreAsync<int>(lane, async token => { await work(token).ConfigureAwait(false); return 0; }, cancelInFlight, linkShutdown, ct);

    public async Task<IDisposable?> AcquireExclusiveGuardAsync(string lane, bool cancelInFlight = false, int timeoutMs = Timeout.Infinite, CancellationToken ct = default) =>
        await AcquireCancellableGuardAsync(lane, cancelInFlight, timeoutMs, ct).ConfigureAwait(false);

    public Task<ExclusiveLaneGuard?> AcquireCancellableGuardAsync(string lane, bool cancelInFlight = false, int timeoutMs = Timeout.Infinite, CancellationToken ct = default) =>
        AcquireGuardCoreAsync(lane, cancelInFlight, linkShutdown: true, timeoutMs, throwOnSuperseded: false, ct);

    private static Task CancelAllSlotsAsync(LaneState state) => CancelSlotsAsync(state.DetachAllSlots());

    private static async Task CancelSlotsAsync(List<CtsSlot>? slots)
    {
        if (slots == null) return;
        foreach (var slot in slots)
            await slot.TryCancelAsync().ConfigureAwait(false);
    }

    private bool IsSuperseded(CtsSlot slot, CancellationToken externalCt, bool linkShutdown) =>
        slot.IsCancellationRequested && !externalCt.IsCancellationRequested && (!linkShutdown || !_shutdownCts.IsCancellationRequested);

    private async Task<ExclusiveLaneGuard?> AcquireGuardCoreAsync(
        string lane,
        bool cancelInFlight,
        bool linkShutdown,
        int timeoutMs,
        bool throwOnSuperseded,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var state = _lanes.GetOrAdd(lane, static _ => new LaneState());
        Interlocked.Increment(ref state.PendingCount);
        var mySlot = new CtsSlot();
        CancellationTokenSource? linkedCts = null;
        var acquired = false;

        void CleanupUnacquired()
        {
            lock (state.Gate) state.ActiveSlots.Remove(mySlot);
            linkedCts?.Dispose();
            mySlot.Dispose();
            Interlocked.Decrement(ref state.PendingCount);
        }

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
            await CancelSlotsAsync(prevSlots).ConfigureAwait(false);

            linkedCts = linkShutdown
                ? CancellationTokenSource.CreateLinkedTokenSource(mySlot.Token, ct, _shutdownCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(mySlot.Token, ct);

            try
            {
                if (timeoutMs == Timeout.Infinite)
                {
                    await state.Semaphore.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                    acquired = true;
                }
                else
                {
                    acquired = await state.Semaphore.WaitAsync(timeoutMs, linkedCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException ex) when (throwOnSuperseded && IsSuperseded(mySlot, ct, linkShutdown))
            {
                throw new OperationSupersededException(lane, ex, mySlot.Token);
            }

            if (!acquired)
            {
                CleanupUnacquired();
                return null;
            }
            return new ExclusiveLaneGuard(state, mySlot, linkedCts);
        }
        catch
        {
            if (!acquired) CleanupUnacquired();
            throw;
        }
    }

    private async Task<T> RunCoreAsync<T>(
        string lane,
        Func<CancellationToken, Task<T>> work,
        bool cancelInFlight,
        bool linkShutdown,
        CancellationToken externalCt)
    {
        using var guard = (await AcquireGuardCoreAsync(lane, cancelInFlight, linkShutdown, Timeout.Infinite, throwOnSuperseded: true, externalCt).ConfigureAwait(false))!;
        if (guard.Slot.IsCancellationRequested)
            throw new OperationSupersededException(lane, guard.Slot.Token);
        try
        {
            return await work(guard.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (IsSuperseded(guard.Slot, externalCt, linkShutdown))
        {
            throw new OperationSupersededException(lane, ex, guard.Slot.Token);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _shutdownCts.Cancel(); } catch { }
        foreach (var state in _lanes.Values) state.Dispose();
        _lanes.Clear();
        _shutdownCts.Dispose();
    }
}
