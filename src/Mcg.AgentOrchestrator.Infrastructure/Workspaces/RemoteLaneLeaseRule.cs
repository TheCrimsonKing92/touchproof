namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record RemoteLanePollEvidence(DateTimeOffset StartedAt, DateTimeOffset EndedAt, bool Failed);

internal interface IRemoteLaneLeaseEvidenceSource
{
    RemoteLaneLeaseVerdict EvaluateLease(DateTimeOffset heartbeat, TimeSpan lease);
}

internal readonly record struct RemoteLaneLeaseVerdict(bool Expired, DateTimeOffset EffectiveHeartbeat,
    RemoteLaneHandleDiagnostics? Snapshot = null);

internal static class RemoteLaneLeaseRule
{
    internal static RemoteLaneLeaseVerdict Decide(IRemoteLaneHandle handle, DateTimeOffset heartbeat,
        DateTimeOffset now, int leaseSeconds)
    {
        var lease = TimeSpan.FromSeconds(leaseSeconds);
        return handle is IRemoteLaneLeaseEvidenceSource source
            ? source.EvaluateLease(heartbeat, lease)
            : new(now - heartbeat > lease, heartbeat);
    }

    internal static RemoteLaneLeaseVerdict Decide(DateTimeOffset heartbeat, DateTimeOffset? renewal,
        RemoteLanePollEvidence? poll, DateTimeOffset? failureStreakStartedAt, bool finished, TimeSpan lease)
    {
        if (renewal is { } newest && newest > heartbeat) heartbeat = newest;
        if (finished || poll is null) return new(false, heartbeat);

        // Queue liveness can also renew the lease during a streak of failed polls.
        if (poll.Failed)
        {
            var streak = failureStreakStartedAt ?? throw new InvalidOperationException("Failed poll has no failure streak.");
            var baseline = streak > heartbeat ? streak : heartbeat;
            return new(poll.EndedAt - baseline > lease, heartbeat);
        }

        return new(poll.StartedAt - heartbeat > lease, heartbeat);
    }

    internal static (double? Median, double? Maximum) PollDurations(List<TimeSpan> durations)
    {
        if (durations.Count == 0) return (null, null);
        var sorted = durations.ToArray();
        Array.Sort(sorted);
        return ((sorted[(sorted.Length - 1) / 2].TotalMilliseconds + sorted[sorted.Length / 2].TotalMilliseconds) / 2,
            sorted[^1].TotalMilliseconds);
    }
}
