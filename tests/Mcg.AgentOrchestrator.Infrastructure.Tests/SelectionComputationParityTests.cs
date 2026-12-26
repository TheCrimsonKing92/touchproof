using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each replay owns its checkout and scopes both source-analysis stores.
public sealed class SelectionComputationParityTests
{
    [Theory]
    [InlineData("e86739bfa5875e54218538fa76821144266662a8", "35a3c3162521806e581ce3e5e6ad0c09c75dd1e2", "Abandoned")]
    [InlineData("9ead607f5a9b4d35ba2d92db3e3ba4df01111655", "97bae3993440576e54534b59c8d8fc50651425df", "Resolved")]
    [InlineData("21fa63ec5252791eca33e4ff874d721f55bb53e4", "483af37a232ad2e366a43bbd176395c379e31abc", "Resolved")]
    public void RecordedGate_PreservesSelectionAndFallback(string candidate, string mainParent, string outcome)
    {
        var source = VerifiedRepositoryRoot.Find();
        var temporary = Directory.CreateTempSubdirectory("mcg-selection-");
        try
        {
            var checkout = Path.Combine(temporary.FullName, "repo");
            Git(temporary.FullName, "clone", "--quiet", "--shared", "--no-checkout", source, checkout);
            Git(checkout, "-c", "core.autocrlf=true", "checkout", "--quiet", "--detach", candidate);
            var changed = Git(checkout, "diff", "--name-only", mainParent, candidate)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            Assert.NotEmpty(changed);
            var settings = AcceptanceGateEngineSettings.Load(checkout);
            // Keep the original unmapped-class fallback in the abandoned recording.
            var lanes = candidate is "21fa63ec5252791eca33e4ff874d721f55bb53e4" or "9ead607f5a9b4d35ba2d92db3e3ba4df01111655"
                ? SupplementRecordedLanes(source, checkout, settings)
                : settings.InfrastructureTestLanes;
            AcceptanceWholeProjectCheck[] checks =
            [
                new("cli", AcceptancePolicyShardPlanner.CliTestsProject),
                new("owner-console", AcceptancePolicyShardPlanner.OwnerConsoleTestsProject)
            ];
            var observation = new AcceptanceGateLanePlan("1", "replay", [], []);
            AcceptanceSelectedExecutionRecord expected;
            using (SourceReaderAnalysisCache.Use(new(null)))
            using (AcceptanceTestClassSourceCache.Use(new AcceptanceTestClassSourceCache(null)))
            {
                var reference = new PreChangeSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce,
                    checkout, changed, engineSettings: settings, integrationBranch: mainParent);
                reference.Transform(lanes, checks);
                expected = Assert.IsType<AcceptanceSelectedExecutionRecord>(reference.Observe(observation).SelectedExecution);
            }
            using (SourceReaderAnalysisCache.Use(new(null)))
            using (AcceptanceTestClassSourceCache.Use(new AcceptanceTestClassSourceCache(null)))
            {
                var current = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce,
                    checkout, changed, engineSettings: settings, integrationBranch: mainParent);
                current.Transform(lanes, checks);
                var actual = Assert.IsType<AcceptanceSelectedExecutionRecord>(current.Observe(observation).SelectedExecution);
                Assert.Equal(outcome, expected.Outcome);
                Assert.Equal(StableSelection(expected), StableSelection(actual));
            }
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private static IReadOnlyList<AcceptanceTestLane> SupplementRecordedLanes(
        string source, string checkout, AcceptanceGateEngineSettings recorded)
    {
        var current = AcceptanceGateEngineSettings.Load(source);
        var currentClasses = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(current, source)
            .Select(test => test.FullName).ToHashSet(StringComparer.Ordinal);
        var recordedMatchers = recorded.InfrastructureTestLanes.Select(AcceptanceLaneMembership.CreateClassMatcher).ToArray();
        var missing = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(recorded, checkout)
            .Select(test => test.FullName)
            .Where(name => currentClasses.Contains(name) && !recordedMatchers.Any(matches => matches(name)))
            .ToArray();
        var lanes = recorded.InfrastructureTestLanes.ToList();
        foreach (var lane in AcceptanceInfrastructureLaneResolver.ResolveIdentity(current, source).Lanes)
        {
            var members = missing.Where(AcceptanceLaneMembership.CreateClassMatcher(lane)).ToArray();
            if (members.Length > 0)
                lanes.Add(AcceptanceBalancedLaneExpander.CreateMemberLane("Replay " + lane.Name, members,
                    current.BalancedLanePool!, lane.ExclusiveResourceKeys));
        }
        return lanes;
    }

    private static string StableSelection(AcceptanceSelectedExecutionRecord record) =>
        JsonSerializer.Serialize(record with
        {
            SelectionMilliseconds = 0,
            UnprovenCoverageWidening = null,
            Lanes = record.Lanes.Select(lane => lane with
            {
                SelectedClasses = lane.SelectedClasses.Order(StringComparer.Ordinal).ToArray(),
                SkippedClasses = lane.SkippedClasses.Order(StringComparer.Ordinal).ToArray()
            }).ToArray()
        });

    private static string Git(string root, params string[] arguments)
    {
        var result = GitCli.Run(root, 120_000, arguments);
        Assert.True(result.Succeeded && !result.DrainTimedOut, $"git {arguments[0]} failed: {result.Output}");
        return result.Output;
    }
}
