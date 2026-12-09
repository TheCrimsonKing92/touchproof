namespace Mcg.AgentOrchestrator.Infrastructure;

// Bounds host waiting for a remote lane; executor test-host budgets keep the full check timeout.
internal static class RemoteLaneDeadline
{
    internal static readonly TimeSpan Floor = TimeSpan.FromMinutes(5);
    internal const double Multiplier = 1.5;
    internal const double FallbackMultiplier = 2.0;
    internal const int MatchingMinimumSamples = 5;

    internal static TimeSpan Resolve(RemoteLaneOfferDecision? decision, TimeSpan checkTimeout)
    {
        if (decision is null) return checkTimeout;

        var inputs = decision.Inputs;
        var seconds = inputs.RemoteSamples >= RemoteLaneOfferPolicy.MinimumSamples &&
                      double.IsFinite(decision.RemoteSeconds) && decision.RemoteSeconds >= 0
            ? decision.RemoteSeconds
            : inputs.LocalSamples >= RemoteLaneOfferPolicy.MinimumSamples
                ? decision.LocalSeconds
                : inputs.ManifestEstimateSeconds;
        return FromEstimate(seconds, checkTimeout);
    }

    internal static TimeSpan FromEstimate(double estimate, TimeSpan checkTimeout)
    {
        if (!double.IsFinite(estimate) || estimate < 0)
            throw new InvalidDataException("Remote lane estimatedSerialSeconds must be a finite non-negative number.");
        var seconds = Math.Max(Floor.TotalSeconds, FallbackMultiplier * estimate);
        return seconds >= checkTimeout.TotalSeconds ? checkTimeout : TimeSpan.FromSeconds(seconds);
    }

    internal static TimeSpan? ResolveAdmitted(TimeSpan fallbackDeadline, double? matchingMedian,
        int matchingSamples, TimeSpan checkTimeout)
    {
        if (checkTimeout < Floor) return null;
        var seconds = matchingSamples >= MatchingMinimumSamples && matchingMedian is { } median &&
            double.IsFinite(median) && median > 0 ? Multiplier * median : fallbackDeadline.TotalSeconds;
        seconds = Math.Max(Floor.TotalSeconds, seconds);
        return seconds >= checkTimeout.TotalSeconds ? checkTimeout : TimeSpan.FromSeconds(seconds);
    }
}
