using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: the fixture owns its repository, state store, and fake build host.
public sealed class ExitSweepPendingBuildReconciledCountTests
{
    [Fact]
    public void TerminalSweep_ReportsPendingRegistrationAndReleasedBuildOnly()
    {
        var fixture = new CompletionBuildEvidenceFixture();
        try
        {
            var runner = fixture.Runner();
            IEnumerable<TerminalGoalSweepRepair> SweepRepairs() =>
                TerminalGoalSweep.Run(fixture.Kernel, fixture.Root, TrunkBranchName.Default, dispatchRunner: runner)
                    .Goals.Where(goal => goal.GoalId == fixture.GoalId)
                    .SelectMany(goal => goal.Repairs)
                    .Where(repair => repair.Kind == "dispatch-exit-reconciled");

            Assert.Null(fixture.Task.CompletionBuildEvidence);
            Assert.Single(SweepRepairs());
            var pending = Assert.IsType<CompletionBuildEvidenceOperation>(fixture.Task.CompletionBuildEvidence);
            Assert.True(pending.IsPending);
            Assert.Equal(1, fixture.Launches);

            Assert.Empty(SweepRepairs());
            Assert.Equal(pending.Id, fixture.Task.CompletionBuildEvidence!.Id);
            Assert.True(fixture.Task.CompletionBuildEvidence.IsPending);
            Assert.Null(fixture.Task.LastVerification);
            Assert.Equal(1, fixture.Launches);

            fixture.Release();
            Assert.Single(SweepRepairs());
            Assert.True(fixture.Task.LastVerification!.Succeeded);
            Assert.True(fixture.Task.CompletionBuildEvidence!.Applied);
            Assert.Equal(pending.Id, fixture.Task.CompletionBuildEvidence.Id);
            Assert.Equal(1, fixture.Launches);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(fixture.Root);
        }
    }

    [Fact]
    public void SweepExitedProcesses_CountsPendingRegistrationAndReleasedBuildOnly()
    {
        var fixture = new CompletionBuildEvidenceFixture();
        try
        {
            var runner = fixture.Runner();
            Assert.Equal(1, runner.SweepExitedProcesses(fixture.Kernel, fixture.GoalId));
            Assert.True(fixture.Task.CompletionBuildEvidence!.IsPending);

            Assert.Equal(0, runner.SweepExitedProcesses(fixture.Kernel, fixture.GoalId));
            Assert.True(fixture.Task.CompletionBuildEvidence!.IsPending);
            Assert.Equal(1, fixture.Launches);

            fixture.Release();
            Assert.Equal(1, runner.SweepExitedProcesses(fixture.Kernel, fixture.GoalId));
            Assert.True(fixture.Task.CompletionBuildEvidence!.Applied);
            Assert.Equal(0, runner.SweepExitedProcesses(fixture.Kernel, fixture.GoalId));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(fixture.Root);
        }
    }
}
