using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

public sealed class AcceptanceLaneDurationReportTests : GoalAcceptanceVerifierTestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GateOutputReportsPerLanePredictionExecutionTimeAndTerminalStatus(bool firstPasses)
    {
        var root = CreateManifestWorkspace("""
            {
              "version": 1,
              "engine": {
                "maxConcurrentShards": 1,
                "infrastructureTestLanes": [
                  { "name": "Alpha", "filter": "FullyQualifiedName=Candidate.Alpha", "estimatedSerialSeconds": 25 },
                  { "name": "Beta", "filter": "FullyQualifiedName=Candidate.Beta", "estimatedSerialSeconds": 8 }
                ]
              },
              "checks": [
                { "name": "infrastructure tests", "type": "dotnet-test", "runner": "vstest",
                  "project": "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj" }
              ],
              "forbiddenChangedPathGlobs": []
            }
            """);
        try
        {
            var clock = new AcceptanceLaneWaitTestClock();
            var lines = new List<string>();
            TestOverrides.OnLaneDurationLineForTests = lines.Add;
            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, (args, _, _) =>
            {
                var filter = Array.IndexOf(args, "--filter");
                if (filter < 0) return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, ""));
                var alpha = args[filter + 1].Contains("Candidate.Alpha", StringComparison.Ordinal);
                clock.Advance(alpha ? 2.5 : 4);
                var success = !alpha || firstPasses;
                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(success ? 0 : 1,
                    success ? "Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1."
                        : "Failed! - Failed: 1, Passed: 0, Skipped: 0, Total: 1."));
            }, clock);

            var result = await verifier.RunAsync(root);

            Assert.Equal(firstPasses, result.Passed);
            Assert.Equal(new[]
            {
                "LANE_DURATION lane=\"infrastructure tests: Alpha\" predicted_seconds=25 actual_seconds=2.5 status=" +
                    (firstPasses ? "passed" : "failed") + " location=local indivisible=false",
                "LANE_DURATION lane=\"infrastructure tests: Beta\" predicted_seconds=8 " +
                    (firstPasses ? "actual_seconds=4 status=passed location=local" : "actual_seconds=unavailable status=not-started location=unassigned") +
                    " indivisible=false"
            }, lines);
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public void ReportIncludesElapsedTimeForCanceledIndivisibleLane()
    {
        var check = new Check
        {
            Name = "remote check",
            SelectedCosts = new(new Dictionary<string, double> { ["Candidate.Long"] = 500 }, SingleGroup: true)
        };

        Assert.Equal("LANE_DURATION lane=\"remote check\" predicted_seconds=500 actual_seconds=7.25 status=canceled location=remote indivisible=true",
            AcceptanceLaneDurationStore.FormatLaneDuration(check, AcceptanceLaneDurationStore.ResolveSortSeconds(check),
                new(TimeSpan.FromSeconds(7.25), "canceled", "remote")));
    }
}
