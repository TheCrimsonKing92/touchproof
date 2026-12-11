namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorFirstTickProgressDeadline(
    DateTimeOffset loopStartedAt, TimeSpan silence, TimeSpan ceiling)
{
    internal enum Limit { None, Silence, Ceiling }

    internal readonly record struct Result(TimeSpan Delay, Limit Armed, Limit Expired);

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
        if (Expired != Limit.None)
            return new(TimeSpan.Zero, Expired, Expired);

        var silenceRemaining = silence - (now - _lastOutputAt);
        var ceilingRemaining = ceiling - (now - loopStartedAt);
        var armed = silenceRemaining < ceilingRemaining ? Limit.Silence : Limit.Ceiling;
        var remaining = armed == Limit.Silence ? silenceRemaining : ceilingRemaining;
        return remaining <= TimeSpan.Zero
            ? new(TimeSpan.Zero, armed, armed)
            : new(remaining, armed, Limit.None);
    }

    internal static string Describe(TimeSpan silence, TimeSpan ceiling, string result, Limit expired) =>
        FormattableString.Invariant(
            $"silence={silence.TotalSeconds}s ceiling={ceiling.TotalSeconds}s first-tick result={result} expired-limit={expired.ToString().ToLowerInvariant()}");
}
