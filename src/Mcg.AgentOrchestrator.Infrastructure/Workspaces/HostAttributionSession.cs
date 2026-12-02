namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class HostAttributionSession : IDisposable
{
    private readonly ProcessOwnerRegistry _registry;
    private readonly HostAttributionReader _native = new();
    private readonly HostAttributionSampler _sampler;
    private readonly HostAttributionStore _store;
    private readonly ITimer _timer;
    private readonly object _gate = new();
    private bool _stopped;

    internal HostAttributionSession(ProcessOwnerRegistry registry, HostAttributionStore store)
    {
        _registry = registry;
        _store = store;
        var clock = TimeProvider.System;
        _sampler = new(clock, registry, _native);
        _sampler.TakeSample();
        _timer = clock.CreateTimer(Tick, null, HostAttributionSampler.SamplePeriod, Timeout.InfiniteTimeSpan);
    }

    private void Tick(object? state)
    {
        lock (_gate)
        {
            if (_stopped)
                return;
            var start = TimeProvider.System.GetTimestamp();
            try
            {
                if (_sampler.TakeSample() is { } sample)
                    _store.Append(sample);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The ledger is best effort and must not end the conductor loop.
            }
            finally
            {
                var remaining = HostAttributionSampler.SamplePeriod - TimeProvider.System.GetElapsedTime(start);
                _timer.Change(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stopped = true;
            _timer.Dispose();
            _registry.Dispose();
            _native.Dispose();
        }
    }
}
