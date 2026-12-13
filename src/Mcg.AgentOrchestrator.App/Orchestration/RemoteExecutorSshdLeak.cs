namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record RemoteExecutorSshdLeak(bool IsLeak, int? SessionCount, TimeSpan? OldestAge)
{
    private const int SessionMargin = 10;
    private const int SessionsPerSlot = 4;

    internal static RemoteExecutorSshdLeak Evaluate(
        int? sessionCount, int slots, DateTimeOffset? oldestStartUtc, DateTimeOffset now)
    {
        if (sessionCount < 0) sessionCount = null;
        var threshold = SessionMargin + (long)SessionsPerSlot * Math.Max(0, slots);
        var oldestAge = now - oldestStartUtc;
        if (oldestAge < TimeSpan.Zero) oldestAge = TimeSpan.Zero;
        return new(sessionCount > threshold, sessionCount, oldestAge);
    }
}
