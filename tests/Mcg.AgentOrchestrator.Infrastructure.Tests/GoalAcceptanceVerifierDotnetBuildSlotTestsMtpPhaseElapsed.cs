using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace GoalAcceptanceVerifierTestsMtpScenarios;

[Xunit.Collection(TestCollections.GoalAcceptanceVerifier)]
[Xunit.Trait("Isolation", "GoalAcceptanceVerifier")]
public sealed class GoalAcceptanceVerifierDotnetBuildSlotTestsMtpPhaseElapsed
    : GoalAcceptanceVerifierTestBase
{
    private const string TargetClass = "PhaseElapsedTargetTests";
    private const string TestSummary = "Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1.";

    [Xunit.Fact]
    public async Task FocusedMtpTimeout_ReportsMeasuredBuildAndTestPhases()
    {
        var check = await RunFocusedMtpAsync(testTimesOut: true);

        Assert.False(check.Passed);
        Assert.Equal(
            "acceptance-check-timeout: reviewer-focused-evidence-infrastructure-tests-fullyqualifiedname-phaseelapsedtargettests elapsed=10m budget=10m",
            check.Name);
        Assert.Matches(
            @"^build-phase elapsed: [1-9][0-9]*s; test-phase elapsed: [0-9]+s; ",
            check.ResultSummary ?? string.Empty);
    }

    [Xunit.Fact]
    public async Task FocusedMtpPass_PreservesTestSummary()
    {
        var check = await RunFocusedMtpAsync(testTimesOut: false);

        Assert.True(check.Passed);
        Assert.Equal(TestSummary, check.ResultSummary);
    }

    private static async Task<AcceptanceCheckResult> RunFocusedMtpAsync(bool testTimesOut)
    {
        var root = CreateManifestWorkspace("""
            { "version": 1, "checks": [], "forbiddenChangedPathGlobs": [] }
            """);
        var goalId = new GoalId(Guid.NewGuid().ToString("N"));
        try
        {
            var phases = new List<string>();
            var verifier = new GoalAcceptanceVerifier(async (args, _, timeout, cancellationToken) =>
            {
                if (args.Contains("build", StringComparer.OrdinalIgnoreCase))
                {
                    if (testTimesOut)
                    {
                        // Give the production stopwatch a positive whole second to report.
                        await Task.Delay(TimeSpan.FromMilliseconds(1100), cancellationToken);
                    }

                    phases.Add("build");
                    return new GoalAcceptanceVerifier.CommandResult(0, "Build succeeded.");
                }

                if (PreReviewFocusedEvidenceVerifierTests.IsMtpExecutableCall(args, "Mcg.AgentOrchestrator.Infrastructure.Tests"))
                {
                    phases.Add("test");
                    Assert.Equal(TimeSpan.FromMinutes(10), timeout);
                    if (testTimesOut)
                    {
                        return new GoalAcceptanceVerifier.CommandResult(
                            -1, "test interrupted", TimedOut: true, Timeout: timeout, Elapsed: timeout);
                    }

                    PreReviewFocusedEvidenceVerifierTests.WriteMtpTrx(args, $"{TargetClass}.ExecutedMember");
                    return new GoalAcceptanceVerifier.CommandResult(0, TestSummary);
                }

                return new GoalAcceptanceVerifier.CommandResult(0, string.Empty);
            });
            var result = await verifier.RunFocusedEvidenceAsync(root, goalId, $"Infrastructure.Tests: {TargetClass}");

            Assert.True(result.Accepted, result.Summary);
            Assert.Equal(new[] { "build", "test" }, phases);
            return Assert.Single(result.Checks);
        }
        finally
        {
            DotnetBuildEnvironmentManager.TryDeleteGoalArtifacts(goalId);
            DeleteDirectoryWithRetry(root);
        }
    }
}
