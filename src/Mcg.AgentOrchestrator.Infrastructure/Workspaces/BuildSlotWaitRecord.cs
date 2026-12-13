namespace Mcg.AgentOrchestrator.Infrastructure;

public enum BuildSlotWaitOutcome { Acquired, TimedOut, Cancelled, Blocked, Faulted }

public sealed record BuildSlotWaitRecord(
    BuildSlotRequesterKind Kind, string Key, long WaitMs, BuildSlotWaitOutcome Outcome,
    int BusyAtRequest, int SlotCount, DateTimeOffset TerminalUtc);

public sealed record BuildSlotWaitObservation(
    BuildSlotRequesterKind Kind, string Key, Action<BuildSlotWaitRecord> Record,
    CancellationToken Deadline = default, CancellationToken CallerCancellation = default);

// The polling caller owns the terminal transition. Cancellation never emits from a callback.
internal sealed class BuildSlotWaitMeter(
    TimeProvider clock, CancellationToken cancellationToken, int slotCount, BuildSlotWaitObservation? observation)
    : IDisposable
{
    internal const int MinimumRecordedWaitMs = 1000;
    private long? _startedAt;
    private int _busyAtRequest;
    private bool _completed;

    internal int CountUnheld(Func<int> countUnheld)
    {
        var startedAt = clock.GetTimestamp();
        var unheld = countUnheld();
        if (_startedAt is null)
        {
            _startedAt = startedAt;
            _busyAtRequest = slotCount - unheld;
        }
        return unheld;
    }

    internal TimeSpan Elapsed => _startedAt is { } start ? clock.GetElapsedTime(start) : TimeSpan.Zero;
    internal bool Registered => _startedAt.HasValue;

    internal DotnetBuildLeaseAcquisition Finish(DotnetBuildLeaseAcquisition result)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Complete(result switch
            {
                DotnetBuildLeaseAcquisition.Acquired => BuildSlotWaitOutcome.Acquired,
                DotnetBuildLeaseAcquisition.SlotsBusy => BuildSlotWaitOutcome.TimedOut,
                DotnetBuildLeaseAcquisition.BuildLockBlocked => BuildSlotWaitOutcome.Blocked,
                _ => throw new InvalidOperationException("Unknown build slot wait result.")
            });
            return result;
        }
        catch
        {
            if (result is DotnetBuildLeaseAcquisition.Acquired acquired) acquired.Lease.Dispose();
            throw;
        }
    }

    private void Complete(BuildSlotWaitOutcome outcome)
    {
        if (_completed) throw new InvalidOperationException("The build slot wait already ended.");
        _completed = true;
        var elapsed = (long)Elapsed.TotalMilliseconds;
        if (observation is not null && elapsed >= MinimumRecordedWaitMs)
            observation.Record(new(observation.Kind, observation.Key, elapsed, outcome,
                _busyAtRequest, slotCount, clock.GetUtcNow()));
    }

    public void Dispose()
    {
        if (!_startedAt.HasValue || _completed) return;
        if (!cancellationToken.IsCancellationRequested) Complete(BuildSlotWaitOutcome.Faulted);
        else if (observation is { Deadline.IsCancellationRequested: true, CallerCancellation.IsCancellationRequested: false })
            Complete(BuildSlotWaitOutcome.TimedOut);
        else Complete(BuildSlotWaitOutcome.Cancelled);
    }
}
