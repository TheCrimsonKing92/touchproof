namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorFirstTickProgressDeadline(
    DateTimeOffset loopStartedAt, TimeSpan silence, TimeSpan ceiling)
{
    internal enum Limit { None, Silence, Ceiling }

    internal readonly record struct Result(TimeSpan Remaining, Limit Armed, Limit Expired)
    {
        internal TimeSpan Delay => Expired == Limit.None ? Remaining : TimeSpan.Zero;
    }

    private DateTimeOffset _lastOutputAt = loopStartedAt;

    internal Limit Expired { get; private set; }

    internal void Observe(DateTimeOffset outputAt)
    {
        // Check the old deadline before moving the silence anchor, including on TICK_END.
        Expired = Evaluate(outputAt).Expired;
        if (Expired == Limit.None && outputAt > _lastOutputAt)
            _lastOutputAt = outputAt;
    }

    internal Result Evaluate(DateTimeOffset now)
    {
        var silenceRemaining = silence - (now - _lastOutputAt);
        var ceilingRemaining = ceiling - (now - loopStartedAt);
        var armed = Expired != Limit.None ? Expired :
            silenceRemaining < ceilingRemaining ? Limit.Silence : Limit.Ceiling;
        var remaining = armed == Limit.Silence ? silenceRemaining : ceilingRemaining;
        return Expired != Limit.None || remaining <= TimeSpan.Zero
            ? new(remaining, armed, armed)
            : new(remaining, armed, Limit.None);
    }
}
