namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed class OwnerConsoleRefreshCoalescer(
    Func<IReadOnlyList<OwnerConductEvent>, OwnerConsoleRefreshScope, Task> refresh,
    TimeSpan? settleInterval = null,
    TimeProvider? timeProvider = null)
{
    private readonly TimeSpan _settle = settleInterval < TimeSpan.Zero
        ? throw new ArgumentOutOfRangeException(nameof(settleInterval))
        : settleInterval ?? TimeSpan.FromMilliseconds(200);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private long? _finished;
    private ITimer? _timer;
    private readonly object _sync = new();
    private readonly List<OwnerConductEvent> _pendingItems = [];
    private OwnerConsoleRefreshScope? _pendingScope;
    private TaskCompletionSource? _completion;

    internal Task Completion { get { lock (_sync) return _completion?.Task ?? Task.CompletedTask; } }

    internal void Request(OwnerConductEvent? item, OwnerConsoleRefreshScope scope)
    {
        lock (_sync)
        {
            if (item is not null) _pendingItems.Add(item);
            _pendingScope = _pendingScope?.Union(scope) ?? scope;
            if (_completion is not null) return;
            _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        // Invoke directly so an idle trigger starts before Request returns.
        _ = DrainAsync();
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            OwnerConductEvent[] items;
            OwnerConsoleRefreshScope scope;
            lock (_sync)
            {
                _timer?.Dispose();
                _timer = null;
                if (_pendingScope is null)
                {
                    _completion!.SetResult();
                    _completion = null;
                    return;
                }
                // Only outstanding work needs a timer. Later arrivals share this drain and deadline.
                if (_finished is long finished)
                {
                    var remaining = _settle - _clock.GetElapsedTime(finished);
                    if (remaining > TimeSpan.Zero)
                    {
                        // Split long intervals at a supported timer duration and recheck on wakeup.
                        var due = remaining > TimeSpan.FromMilliseconds(int.MaxValue)
                            ? TimeSpan.FromMilliseconds(int.MaxValue) : remaining;
                        _timer = _clock.CreateTimer(state => _ = DrainAsync(), null, due, Timeout.InfiniteTimeSpan);
                        return;
                    }
                }
                items = _pendingItems.ToArray();
                scope = _pendingScope;
                _pendingItems.Clear();
                _pendingScope = null;
            }
            try { await refresh(items, scope).ConfigureAwait(false); }
            // Refresh reports its own errors. A failed/cancelled batch must still drain pending work.
            catch (Exception) { }
            var finishedAt = _clock.GetTimestamp();
            lock (_sync) _finished = finishedAt;
        }
    }
}
