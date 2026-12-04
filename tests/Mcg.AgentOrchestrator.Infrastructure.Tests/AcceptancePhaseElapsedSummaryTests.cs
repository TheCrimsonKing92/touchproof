using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AcceptancePhaseElapsedSummaryTests
{
    [Xunit.Theory]
    [Xunit.InlineData(125900L, 600000L, null,
        "build-phase elapsed: 125s; test-phase elapsed: 600s; elapsed=10m budget=10m")]
    [Xunit.InlineData(0L, 600999L, null,
        "build-phase elapsed: 0s; test-phase elapsed: 600s; elapsed=10m budget=10m")]
    [Xunit.InlineData(1999L, 2999L, "base-build-cache hit=1",
        "build-phase elapsed: 1s; test-phase elapsed: 2s; base-build-cache hit=1; elapsed=10m budget=10m")]
    public void TimedOutTest_PrefixesIndependentlyTruncatedPhaseDurations(
        long buildMilliseconds, long testMilliseconds, string? buildPhaseSummary, string expected)
    {
        var result = new AcceptanceCheckResult(
            "acceptance-check-timeout: tests elapsed=10m budget=10m", false, -1, null,
            DurationMilliseconds: testMilliseconds, ResultSummary: "elapsed=10m budget=10m",
            CompletionDecision: new(false, AcceptanceShardCompletionPredicates.TimedOut, true, -1, null, null, "missing"));

        Assert.Equal(expected, AcceptancePhaseElapsedSummary.Combine(result, buildPhaseSummary, buildMilliseconds));
    }

    [Xunit.Theory]
    [Xunit.InlineData("Passed: 1", null, "Passed: 1")]
    [Xunit.InlineData("Passed: 1", "base-build-cache hit=1", "base-build-cache hit=1; Passed: 1")]
    [Xunit.InlineData(null, null, null)]
    public void CompletedTest_PreservesSummary(string? summary, string? buildPhaseSummary, string? expected)
    {
        var result = new AcceptanceCheckResult("tests", true, 0, null,
            DurationMilliseconds: 2000, ResultSummary: summary,
            CompletionDecision: new(true, null, false, 0, 1, 1, "completed"));

        Assert.Equal(expected, AcceptancePhaseElapsedSummary.Combine(result, buildPhaseSummary, 1000));
    }

    [Xunit.Fact]
    public void CaptureLimitedTest_PreservesSummary()
    {
        var result = new AcceptanceCheckResult(
            "acceptance-check-capture-limit: tests elapsed=2s budget=10m", false, -1, null,
            DurationMilliseconds: 2000, ResultSummary: "Total: 1",
            CompletionDecision: new(false, AcceptanceShardCompletionPredicates.TimedOut, true, -1, null, null, "missing"));

        Assert.Equal("base-build-cache hit=1; Total: 1",
            AcceptancePhaseElapsedSummary.Combine(result, "base-build-cache hit=1", 1000));
    }
}
