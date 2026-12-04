namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptancePhaseElapsedSummary
{
    internal static string? Combine(
        AcceptanceCheckResult testResult, string? buildPhaseSummary, long buildMilliseconds)
    {
        var summary = buildPhaseSummary is null
            ? testResult.ResultSummary
            : AcceptanceDotnetBuildPhase.PrefixResultSummary(buildPhaseSummary, testResult.ResultSummary);

        // Completion evidence marks both process timeouts and capture limits as interrupted.
        if (testResult.CompletionDecision?.TimedOut != true ||
            testResult.Name.StartsWith("acceptance-check-capture-limit:", StringComparison.Ordinal))
        {
            return summary;
        }

        var buildSeconds = Math.Max(0, buildMilliseconds) / 1000;
        var testSeconds = Math.Max(0, testResult.DurationMilliseconds ?? 0) / 1000;
        var phaseSummary = FormattableString.Invariant(
            $"build-phase elapsed: {buildSeconds}s; test-phase elapsed: {testSeconds}s");
        return AcceptanceDotnetBuildPhase.PrefixResultSummary(phaseSummary, summary);
    }
}
