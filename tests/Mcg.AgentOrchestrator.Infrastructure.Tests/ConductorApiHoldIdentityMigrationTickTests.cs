using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

// Parallel-safe: the conductor uses a private workspace and injected migration credentials.
public sealed class ConductorApiHoldIdentityMigrationTickTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Tick_PersistsRewrittenTerminalGoalThroughGoalCallback(bool hasEligibleGoal)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var clock = new ProviderHoldScenarioClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = ProviderHoldDispatchScenarioTests.Record(kernel, clock, "You've hit your weekly limit", "",
            credential: null, apiRoute: ConductorApiHoldIdentityMigrationTests.LegacyIdentity);
        var task = Assert.Single(goal.Tasks);
        kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, "Fixture provider failure.");
        kernel.EscalateTaskFailure(goal.Id, task.Id, "Fixture provider failure.");
        Assert.Equal(GoalStatus.Failed, goal.Status);

        string? scopedGoalId = null;
        if (hasEligibleGoal)
        {
            var scopedGoal = ProviderHoldDispatchScenarioTests.NewGoal(kernel);
            InfrastructureTestSupport.MarkGoalRefined(kernel, scopedGoal);
            scopedGoalId = scopedGoal.Id.Value;
        }

        var migration = ConductorApiHoldIdentityMigrationTests.CreateMigration(ConductorApiHoldIdentityMigrationTests.Key);
        var shortIdentity = migration.Fingerprint!.Compute(ConductorApiHoldIdentityMigrationTests.Key);
        var loop = new ConductorBatchLoop(utcNow: () => clock.UtcNow, workspace: fixture.Workspace)
        {
            HoldIdentityMigration = migration,
        };
        var driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true), getRunningCount: () => 2,
            dispatchAndStart: _ => throw new InvalidOperationException("The worker cap must prevent dispatch."),
            hasGateReadyGoal: () => false, utcNow: () => clock.UtcNow);
        var persisted = new List<(string? Identity, string Binding)>();

        InfrastructureTestSupport.CaptureConsole(() =>
        {
            var summary = loop.Run(kernel, driver, ConductorAutonomyPolicy.Conservative with { MaxConcurrentPaidWorkers = 2 },
                Path.Combine(fixture.Workspace.RootDirectory, "stop"), onlyGoalId: scopedGoalId, maxIterations: 1,
                watchInterval: TimeSpan.FromSeconds(1), sleepFunc: _ => false,
                persistGoalTick: (current, ids) =>
                {
                    if (ids.Contains(goal.Id))
                    {
                        var dispatch = Assert.Single(current.GetTask(goal.Id, task.Id).DispatchHistory);
                        persisted.Add((dispatch.ClaudeApiHoldIdentity, ProviderHoldBinding.From(dispatch).Key));
                    }
                });
            Assert.Equal(1, summary.Ticks);
            Assert.Equal(hasEligibleGoal ? 1 : 0, summary.Held);
        });

        var entry = Assert.Single(persisted);
        Assert.Equal(shortIdentity, entry.Identity);
        Assert.Contains(shortIdentity, entry.Binding, StringComparison.Ordinal);
        Assert.DoesNotMatch("[0-9a-fA-F]{64}", entry.Binding);
    }
}
