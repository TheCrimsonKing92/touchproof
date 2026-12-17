namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class OrphanFixturePassGate
{
    internal static readonly TimeSpan DefaultCadence = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private long? _lastStartedAt;

    internal OrphanFixturePassGate(TimeProvider clock, TimeSpan cadence)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(cadence, TimeSpan.Zero);
        _clock = clock;
        Cadence = cadence;
    }

    internal TimeSpan Cadence { get; }

    internal bool TryBeginPass()
    {
        lock (_gate)
        {
            var now = _clock.GetTimestamp();
            if (_lastStartedAt is { } startedAt && _clock.GetElapsedTime(startedAt, now) < Cadence)
                return false;

            _lastStartedAt = now;
            return true;
        }
    }

    internal void Reset()
    {
        lock (_gate)
            _lastStartedAt = null;
    }
}
