using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;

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
                  { "name": "Alpha", "filter": "FullyQualifiedName~Candidate.Alpha", "estimatedSerialSeconds": 25 },
                  { "name": "Beta", "filter": "FullyQualifiedName~Candidate.Beta", "estimatedSerialSeconds": 8 }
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
                "SELECTED_COST selected=0 measured=0 fallback=0 lanes=2 fallback_oversized=0",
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

    [Theory]
    [InlineData(false, 1, 2)]
    [InlineData(true, 2, 1)]
    public async Task GateOutputCountsSelectedCliLaneAlongsideInfrastructurePartition(
        bool hasCliMedian, int measured, int fallback)
    {
        var root = CreateManifestWorkspace($$"""
            {
              "version": 1,
              "engine": {
                "selectedExecutionMode": "Enforce",
                "maxConcurrentShards": 1,
                "infrastructureTestLanes": [
                  { "name": "Alpha", "estimatedSerialSeconds": 90,
                    "filter": "FullyQualifiedName~Candidate.Measured|FullyQualifiedName~Candidate.Fallback|FullyQualifiedName~Candidate.Unselected" }
                ]
              },
              "checks": [
                { "name": "infrastructure tests", "type": "dotnet-test", "runner": "vstest", "project": "{{InfrastructureTestsProject}}" },
                { "name": "cli tests", "type": "dotnet-test", "runner": "vstest", "project": "{{CliTestsProject}}" },
                { "name": "whitespace", "type": "command", "command": "git", "arguments": ["diff", "--check"] }
              ],
              "forbiddenChangedPathGlobs": []
            }
            """);
        try
        {
            foreach (var project in new[] { InfrastructureTestsProject, CliTestsProject })
            {
                var path = Path.Combine(root, project);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, """<Project Sdk="Microsoft.NET.Sdk" />""");
            }
            File.WriteAllText(Path.Combine(root, "global.json"), "{}");
            List<AcceptanceClassDurationHistoryStore.Sample> samples =
                [new("measured-attempt", "Alpha", "Candidate.Measured", 15)];
            if (hasCliMedian) samples.Add(new("measured-attempt", "cli tests", "Candidate.CliReached", 10));
            Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(root, "measured-attempt",
                samples, window: 5, completed: true, passed: true));

            var lines = new List<string>();
            var filters = new List<string>();
            TestOverrides.OnLaneDurationLineForTests = lines.Add;
            TestOverrides.ReadSelectedExecutionForTests = (_, _) => new(
                ReverseDependencyTestSelection.Resolved(["Candidate.Measured", "Candidate.Fallback", "Candidate.CliReached"]),
                [new("Candidate.Measured", null), new("Candidate.Fallback", null), new("Candidate.Unselected", null)],
                [], ProjectClasses: _ => [new("Candidate.CliReached", null), new("Candidate.CliUnselected", null)]);
            var verifier = VstestCompleteOutputFixture.Verifier(TestOverrides, (args, _, _) =>
            {
                var filter = Array.IndexOf(args, "--filter");
                if (filter >= 0) filters.Add(args[filter + 1]);
                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0,
                    "Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1."));
            });

            var result = await verifier.RunAsync(root, changedFiles: ["global.json"]);

            Assert.True(result.Passed, result.OutputTail);
            Assert.Equal(2, filters.Count);
            Assert.Contains("(FullyQualifiedName=Candidate.CliReached)", filters);
            Assert.Equal($"SELECTED_COST selected=3 measured={measured} fallback={fallback} lanes=2 fallback_oversized=0",
                Assert.Single(lines, line => line.StartsWith("SELECTED_COST ", StringComparison.Ordinal)));
            Assert.Single(lines, line => line.StartsWith("LANE_DURATION ", StringComparison.Ordinal));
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
