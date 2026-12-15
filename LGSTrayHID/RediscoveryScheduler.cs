namespace LGSTrayHID;
internal sealed class RediscoveryScheduler : IDisposable {
    internal static IReadOnlyList<TimeSpan> DefaultRetrySchedule { get; } =
        new[] { 0, 300, 1000, 2500, 5000 }.Select(ms => TimeSpan.FromMilliseconds(ms)).ToArray();
    private enum Trigger { Arrival, Delayed }
    private readonly Dictionary<Trigger, CancellationTokenSource> _active = [];
    private readonly Func<string, bool, CancellationToken, Task<bool>> _runPass;
    private readonly CancellationToken _lifetimeToken;
    private readonly IReadOnlyList<TimeSpan> _retryDelays;
    private volatile bool _disposed;
    public RediscoveryScheduler(Func<string, bool, CancellationToken, Task<bool>> runPass, CancellationToken lifetimeToken,
        IReadOnlyList<TimeSpan>? retryDelays = null) {
        (_runPass, _lifetimeToken) = (runPass, lifetimeToken);
        _retryDelays = retryDelays ?? DefaultRetrySchedule;
        if (_retryDelays.Count == 0 || _retryDelays.Any(delay => delay < TimeSpan.Zero) ||
            !_retryDelays.SequenceEqual(_retryDelays.OrderBy(delay => delay)))
            throw new ArgumentException("Rediscovery retry delays must be non-negative and ordered.", nameof(retryDelays));
    }

    public Task RunNowAsync(string reason, CancellationToken cancellationToken, bool retryIncompleteOnly = false) {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _runPass(reason, retryIncompleteOnly, cancellationToken);
    }
    public Task RunBoundedAsync(string reason, CancellationToken cancellationToken) =>
        Retry(reason, cancellationToken, incompleteOnly: false);
    public Task RunIncompleteRetryAsync(string reason, CancellationToken cancellationToken) =>
        Retry(reason, cancellationToken, incompleteOnly: true);
    private Task Retry(string reason, CancellationToken token, bool incompleteOnly) {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return RunRetrySequenceAsync(reason, token, incompleteOnly);
    }
    public Task RestartArrivalBurst(string reason) =>
        Replace(Trigger.Arrival, token => RunRetrySequenceAsync(reason, token, incompleteOnly: false, burst: true));
    public Task ScheduleLatest(TimeSpan delay, string reason, bool retryIncompleteOnly = false) {
        if (delay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay));
        return Replace(Trigger.Delayed, async token => {
            await Task.Delay(delay, token);
            await _runPass(reason, retryIncompleteOnly, token);
        });
    }
    private Task Replace(Trigger trigger, Func<CancellationToken, Task> work) {
        CancellationTokenSource current;
        CancellationTokenSource? previous;
        lock (_active) {
            ObjectDisposedException.ThrowIf(_disposed, this);
            current = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
            previous = _active.GetValueOrDefault(trigger);
            _active[trigger] = current;
        }
        Cancel(previous);
        return Task.Run(async () => {
            try { await work(current.Token); }
            catch (OperationCanceledException) when (current.IsCancellationRequested) { }
            finally {
                lock (_active) { if (_active.GetValueOrDefault(trigger) == current) _active.Remove(trigger); }
                current.Dispose();
            }
        });
    }

    // Cancellation runs callbacks outside the lock. The previous owner may already have finished.
    private static void Cancel(CancellationTokenSource? source) {
        try { source?.Cancel(); } catch (ObjectDisposedException) { }
    }
    public void Dispose() {
        CancellationTokenSource[] pending;
        lock (_active) {
            if (_disposed) return;
            _disposed = true;
            pending = [.. _active.Values];
            _active.Clear();
        }
        foreach (var source in pending) Cancel(source);
    }

    private async Task RunRetrySequenceAsync(string reason, CancellationToken token, bool incompleteOnly, bool burst = false) {
        Stopwatch elapsed = Stopwatch.StartNew();
        for (int attempt = 0; attempt < _retryDelays.Count; attempt++) {
            var wait = _retryDelays[attempt] - elapsed.Elapsed;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
            token.ThrowIfCancellationRequested();
            try {
                bool incomplete = await _runPass(reason, incompleteOnly || attempt > 0, token);
                if (!burst && !incomplete) return;
            } catch when (burst && !token.IsCancellationRequested) { }
        }
    }
}
