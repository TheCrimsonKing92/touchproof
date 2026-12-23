using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each fixture owns its repository, database and event log.
public sealed class ConductorBatchLoopTestsWakeSweepDecisionPersistence(ITestOutputHelper output)
{
    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    [InlineData("plain")]
    [InlineData("skipped")]
    [InlineData("fault")]
    public void WakeSweepMergeEvidenceTerminalization_CheckpointKeepsDecisionAcrossReload(string scenario)
    {
        using var fixture = new ConductorDecisionPersistenceLoopFixture(output);
        fixture.RunWakeMergeEvidence(scenario);

        Assert.True(fixture.TerminalizedListObserved);
        Assert.True(fixture.DecisionStoredBeforeWakeRecovery);
        Assert.Equal(GoalStatus.Completed, fixture.StoredGoal().Status);
        fixture.AssertStoredDecision(ConductorDecisionPersistenceLoopFixture.TerminalizationMessage, expectedTick: 2);
        if (scenario == "skipped") Assert.Contains(GoalSnapshotSaveDisposition.Skipped, fixture.SaveDispositions);
        if (scenario == "fault") Assert.True(fixture.SweepFaultObserved);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void WakeSweepThenMainSweepSameTick_StoresDecisionExactlyOnce()
    {
        using var fixture = new ConductorDecisionPersistenceLoopFixture(output);
        fixture.RunWakeMergeEvidence("skipped");

        Assert.True(fixture.DecisionStoredBeforeMainSweep);
        Assert.False(fixture.MainSweepCheckpointedGoal);
        Assert.Equal(GoalStatus.Completed, fixture.StoredGoal().Status);
        fixture.AssertStoredDecision(ConductorDecisionPersistenceLoopFixture.TerminalizationMessage, expectedTick: 2);
    }
}
