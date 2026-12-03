using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each replay owns its checkout and scopes both source-analysis stores.
public sealed class SelectionComputationParityTests
{
    [Theory]
    [InlineData("e86739bfa5875e54218538fa76821144266662a8", "35a3c3162521806e581ce3e5e6ad0c09c75dd1e2", "Abandoned", true)]
    [InlineData("9ead607f5a9b4d35ba2d92db3e3ba4df01111655", "97bae3993440576e54534b59c8d8fc50651425df", "Resolved", false)]
    [InlineData("21fa63ec5252791eca33e4ff874d721f55bb53e4", "483af37a232ad2e366a43bbd176395c379e31abc", "Resolved", false)]
    public void RecordedGate_PreservesSelectionAndFallback(string candidate, string mainParent, string outcome,
        bool expectsHeavyFixtureGuards)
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
            AcceptanceWholeProjectCheck[] checks =
            [
                new("cli", AcceptancePolicyShardPlanner.CliTestsProject),
                new("owner-console", AcceptancePolicyShardPlanner.OwnerConsoleTestsProject)
            ];
            var observation = new AcceptanceGateLanePlan("1", "replay", [], []);
            AcceptanceSelectedExecutionRecord expected;
            string[] heavyFixtureGuards = [];
            using (SourceReaderAnalysisCache.Use(new(null)))
            using (AcceptanceTestClassSourceCache.Use(new AcceptanceTestClassSourceCache(null)))
            {
                var reference = new PreChangeSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce,
                    checkout, changed, engineSettings: settings, integrationBranch: mainParent,
                    read: (root, paths) =>
                    {
                        var input = PreChangeImpactSelectionReader.ReadLive(root, paths, settings, mainParent, new());
                        heavyFixtureGuards = HeavyFixtureBaselineGuardClasses.Select(paths, input.Classes).ToArray();
                        return input;
                    });
                reference.Transform(settings.InfrastructureTestLanes, checks);
                expected = Assert.IsType<AcceptanceSelectedExecutionRecord>(reference.Observe(observation).SelectedExecution);
            }
            using (SourceReaderAnalysisCache.Use(new(null)))
            using (AcceptanceTestClassSourceCache.Use(new AcceptanceTestClassSourceCache(null)))
            {
                var current = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce,
                    checkout, changed, engineSettings: settings, integrationBranch: mainParent);
                current.Transform(settings.InfrastructureTestLanes, checks);
                var actual = Assert.IsType<AcceptanceSelectedExecutionRecord>(current.Observe(observation).SelectedExecution);
                Assert.Equal(outcome, expected.Outcome);
                Assert.Equal(expectsHeavyFixtureGuards, heavyFixtureGuards.Length > 0);
                Assert.All(heavyFixtureGuards, name => Assert.Contains(name, actual.GuardClasses));

                var addedGuards = heavyFixtureGuards.Except(expected.GuardClasses, StringComparer.Ordinal)
                    .ToHashSet(StringComparer.Ordinal);
                Assert.Equal(StableSelection(expected), StableSelection(actual with
                {
                    GuardClasses = actual.GuardClasses.Where(name => !addedGuards.Contains(name)).ToArray()
                }));
            }
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private static string StableSelection(AcceptanceSelectedExecutionRecord record) =>
        JsonSerializer.Serialize(record with
        {
            SelectionMilliseconds = 0,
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
