using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;

public sealed class ProviderHoldSeedSnapshotRetentionTests
{
    [Fact]
    public async Task Seed_RetainsSparseOwnersAndMarkersWithTheSameEvaluation()
    {
        using var fixture = new ProviderHoldSeedFixture();
        await fixture.PopulateResetCaseAsync(legacyArchive: null);
        var plainId = ProviderHoldSeedFixture.Id(806);
        await fixture.Repository.SaveGoalSnapshotsAsync(
            [new(plainId, "Plain finished goal", GoalStatus.Completed,
                [new(plainId, "Finished task", AgentRole.Tester, WorkTaskStatus.Completed,
                    null, null, null, [], null, null)], [])],
            TestContext.Current.CancellationToken);
        var ids = new[] { new GoalId(ProviderHoldSeedFixture.Id(799)), new GoalId(ProviderHoldSeedFixture.Id(805)) };
        var canonical = await fixture.Repository.LoadGoalsAsync(ids, TestContext.Current.CancellationToken);
        var kernel = new AgentOrchestratorKernel();

        var seeded = Assert.IsType<ProviderHoldHistoryStartupSeed.Result>(
            ProviderHoldHistoryStartupSeed.Apply(kernel, fixture.Repository, _ => { }));

        Assert.Equal(ids, kernel.ProviderHoldHistory.Retained.Select(goal => goal.Id));
        Assert.Empty(kernel.ProviderHoldHistory.Retained.Where(goal => goal.Objective != "Provider seed input"));
        Assert.All(kernel.ProviderHoldHistory.Retained, goal =>
        {
            Assert.True(goal.IsTerminal);
            Assert.False(goal.IsMetadataOnly);
        });

        // Baseline derived from the previous seed's evaluation of the 799 refusal and 805 reset.
        var placed = new DateTimeOffset(2025, 1, 1, 13, 19, 0, TimeSpan.Zero);
        var due = new DateTimeOffset(2025, 1, 3, 0, 0, 0, TimeSpan.Zero);
        var hold = new ProviderBudgetExhaustionHold("Anthropic", "anthropic::c:/profiles/held",
            "provider+credential", ids[0], new TaskId(ids[0].Value), placed, "receipt-799")
        {
            HasUsageLimitDiagnostic = true
        };
        var schedule = new ProviderBudgetHoldSchedule(hold, 1, due, "operator", due, false, null, null, "none")
        {
            LastProbeAt = placed,
            ResetIntentId = "fixture-reset",
            LastActionableFailure = ProviderFailureKind.BudgetExhausted,
            LastActionableFailureAt = placed
        };
        var entry = Assert.Single(seeded.Index.Evaluations);
        Assert.Equal(hold.BindingIdentity, entry.Key);
        Assert.Equal(new ProviderHoldSeedEvaluation(schedule, 1, 8, 2, 1), entry.Value);

        foreach (var (now, overdue) in new (DateTimeOffset Now, DateTimeOffset? Overdue)[]
                 { (due.AddHours(-1), null), (due, due), (due.AddHours(1), due) })
        {
            var row = Assert.Single(ProviderUsageHoldView.Read(kernel.ProviderHoldScope, now));
            Assert.Equal(Assert.Single(ProviderUsageHoldView.Read(canonical.Goals, now)), row);
            Assert.Equal(hold, row.Hold);
            Assert.Equal(schedule, row.Schedule);
            Assert.Equal(overdue, row.OverdueSince);
            Assert.Equal(schedule, ProviderBudgetHoldSchedules.Evaluate(kernel.ProviderHoldScope, hold, now));
        }
    }
}
