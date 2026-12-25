using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Coordinator = Mcg.AgentOrchestrator.App.Orchestration.ConductorParallelAcceptanceAttemptCoordinator;

// Parallel-safe: fake launch in a private workspace. Only child dictionaries are changed.
public sealed class AcceptanceHalfHostLaneEnvironmentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyHeldAttemptsChangeEnvironmentAndSlotsStayFixed(bool focused)
    {
        const string key = AcceptanceShardConcurrencyBudget.HalfHostLaneVariable;
        var root = CreateTempDirectory();
        try
        {
            var attempt = Launch(root, focused);
            var policy = ConductorAutonomyPolicy.Conservative with { AcceptanceWidth = 3 };
            var off = attempt with { PolicyJson = policy.ToJson() };
            var on = attempt with { PolicyJson = (policy with { AcceptanceHalfHostLaneConcurrency = true }).ToJson() };
            var baseline = EnvironmentFor(off);
            Assert.False(baseline.ContainsKey(key));
            foreach (var missing in new string?[] { null, "", "not json" })
                Assert.False(EnvironmentFor(attempt with { PolicyJson = missing }).ContainsKey(key));

            var held = EnvironmentFor(on);
            Assert.Equal("1", held[key]);
            Assert.True(AcceptanceShardConcurrencyBudget.IsHalfHost(held[key]));
            Assert.False(AcceptanceShardConcurrencyBudget.IsHalfHost(null));
            Assert.False(AcceptanceShardConcurrencyBudget.IsHalfHost("0"));
            var expected = new Dictionary<string, string?>(baseline) { [key] = "1" };
            Assert.Equal(expected.OrderBy(pair => pair.Key), held.OrderBy(pair => pair.Key));
            Assert.Equal((4, 5, 3), Capacity(off));
            Assert.Equal(Capacity(off), Capacity(on));
            GoalAcceptanceVerifier.ConfigureHermeticVerificationEnvironment(held, root);
            Assert.False(held.ContainsKey(key));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static (int Slots, int Shards, int Width) Capacity(ConductorParallelAcceptanceAttempt attempt)
    {
        var manifest = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "config", "acceptance-manifest.json"));
        using var document = JsonDocument.Parse(manifest);
        return (document.RootElement.GetProperty("engine").GetProperty("slotCount").GetInt32(),
            AcceptanceGateEngineSettings.Parse(manifest).MaxConcurrentShards,
            Coordinator.ResolveAttemptPolicy(attempt).AcceptanceWidth);
    }

    private static IDictionary<string, string?> EnvironmentFor(ConductorParallelAcceptanceAttempt attempt) =>
        Coordinator.BuildOwnedProcessStartInfo(attempt, null, "dotnet", ["Mcg.AgentOrchestrator.App.dll"]).Environment;

    private static ConductorParallelAcceptanceAttempt Launch(string root, bool focused)
    {
        var goal = new Goal(GoalId.New(), "Lane environment",
            [new TaskSpec(TaskId.New(), "Verify launch", AgentRole.Developer)]);
        var candidate = ConductorParallelAcceptanceCandidate.Create(goal, 0, ["src/Feature.cs"], "branch", "main");
        ConductorParallelAcceptanceAttempt? captured = null;
        var coordinator = new Coordinator(root, "main", executionDirectory: root,
            isProcessAlive: _ => true, launchOwnedProcess: launch =>
            {
                captured = launch.Attempt;
                return new ConductorParallelAcceptanceOwnedProcessLaunchResult(8700);
            });
        if (focused)
            _ = coordinator.EvaluateFocusedEvidence(candidate, ConductorAutonomyPolicy.Conservative, "Lane evidence",
                (_, _, _, _) => throw new InvalidOperationException("Unexpected inline focused check."));
        else
            _ = coordinator.Evaluate(candidate, ConductorAutonomyPolicy.Conservative,
                (_, _, _, _, _) => throw new InvalidOperationException("Unexpected inline gate."));
        return Assert.IsType<ConductorParallelAcceptanceAttempt>(captured);
    }
}
