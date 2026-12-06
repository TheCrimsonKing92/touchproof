using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class ConductorStatusUserPathView
{
    internal static string FormatLine(ConductorStatusSnapshot.UserPathObservation? observation)
    {
        if (observation?.Assessment is not { } assessment)
            return $"User PATH: unavailable ({UnavailableReason(observation)})";

        var health = assessment.IsUnhealthy ? "unhealthy" : "healthy";
        return FormattableString.Invariant(
            $"User PATH: {health} length={assessment.LengthChars}/{UserPathAssessment.ThresholdChars} entries={assessment.EntryCount} stale_sandbox_entries={assessment.StaleSandboxEntryCount}");
    }

    internal static object JsonObject(ConductorStatusSnapshot.UserPathObservation? observation)
    {
        var assessment = observation?.Assessment;
        return new
        {
            available = assessment is not null,
            healthy = assessment is null ? (bool?)null : !assessment.IsUnhealthy,
            lengthChars = assessment?.LengthChars,
            thresholdChars = assessment is null ? (int?)null : UserPathAssessment.ThresholdChars,
            entryCount = assessment?.EntryCount,
            staleSandboxEntryCount = assessment?.StaleSandboxEntryCount,
            reason = assessment is null ? UnavailableReason(observation) : null
        };
    }

    private static string UnavailableReason(ConductorStatusSnapshot.UserPathObservation? observation) =>
        observation?.UnavailableReason ?? "not-read";
}
