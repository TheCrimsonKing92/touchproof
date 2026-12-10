using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: this fixture owns its repository, child probe, state store and digest observer.
public sealed class ExitSweepPendingBuildDigestTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingSweepsReuseTheOperationAndCompletionUsesOneFreshDigest(bool refreshBeforeSweep)
    {
        var fixture = new CompletionBuildEvidenceFixture();
        var previousObserver = SweepReceiptDigestEvaluation.ComputationObserved.Value;
        try
        {
            var runner = fixture.Runner();
            var digests = new List<(string Root, bool Pending, bool Applied)>();
            void Observe(string root) => digests.Add((root,
                fixture.Task.CompletionBuildEvidence?.IsPending == true,
                fixture.Task.LastVerification is not null));

            SweepReceiptDigestEvaluation.ComputationObserved.Value = Observe;
            string? operationId = null;
            for (var sweep = 0; sweep < 3; sweep++)
            {
                runner.SweepExitedProcesses(fixture.Kernel);
                var pending = Assert.IsType<CompletionBuildEvidenceOperation>(fixture.Task.CompletionBuildEvidence);
                Assert.True(pending.IsPending);
                operationId ??= pending.Id;
                Assert.Equal(operationId, pending.Id);
                Assert.Null(fixture.Task.LastVerification);

                var digestsBeforeRefresh = digests.Count;
                var refresh = runner.RefreshLatestProcessWithOutcome(fixture.Kernel, fixture.GoalId, fixture.TaskId);
                Assert.Equal(operationId, refresh.PendingBuildEvidence?.Id);
                Assert.Equal(digestsBeforeRefresh, digests.Count);
                Assert.Null(fixture.Task.LastVerification);
            }
            Assert.InRange(digests.Count, 0, 1);
            Assert.Equal(1, fixture.Launches);
            var pendingAttempts = digests.Count;

            SweepReceiptDigestEvaluation.ComputationObserved.Value = previousObserver;
            fixture.Release();
            SweepReceiptDigestEvaluation.ComputationObserved.Value = Observe;
            if (refreshBeforeSweep)
            {
                var refresh = new GoalDispatchOperations().RefreshDispatches(fixture.Kernel, fixture.Goal, runner);
                Assert.Single(refresh.RefreshOutcomes!);
                Assert.Equal(pendingAttempts + 1, digests.Count);
                Assert.True(fixture.Task.LastVerification!.Succeeded);
            }
            runner.SweepExitedProcesses(fixture.Kernel);

            Assert.Equal(pendingAttempts + 1, digests.Count);
            Assert.Equal((fixture.Task.LastProcess!.WorkingDirectory, false, false), digests[^1]);
            Assert.True(fixture.Task.LastVerification!.Succeeded);
            Assert.True(fixture.Task.CompletionBuildEvidence!.Applied);
            Assert.Equal(operationId, fixture.Task.CompletionBuildEvidence.Id);

            Assert.Equal(0, runner.SweepExitedProcesses(fixture.Kernel));
            Assert.Equal(pendingAttempts + 1, digests.Count);
        }
        finally
        {
            SweepReceiptDigestEvaluation.ComputationObserved.Value = previousObserver;
            SharedTestSupport.RemoveTempDirectory(fixture.Root);
        }
    }

    [Fact]
    public void TerminalOperationRetriesDigestBeforeApplyingFailure()
    {
        var fixture = new CompletionBuildEvidenceFixture();
        try
        {
            var runner = fixture.Runner();
            runner.SweepExitedProcesses(fixture.Kernel);
            fixture.Release(CompletionBuildEvidencePhase.CompilerFailure, receipt: false);
            var timedOut = new SweepReceiptDigestMetrics(TimeProvider.System);

            using (WorktreeScanDeadline.UseFactory((_, site) => site == nameof(WorktreeTreeDigest)
                ? WorktreeChangeSetScannerDeadlineTests.DeadlineAfter(2) : null))
            {
                runner.SweepExitedProcesses(fixture.Kernel, fixture.GoalId, timedOut);
            }

            Assert.Single(timedOut.Deadlines);
            Assert.Equal(CompletionBuildEvidencePhase.CompilerFailure, fixture.Task.CompletionBuildEvidence!.Phase);
            Assert.False(fixture.Task.CompletionBuildEvidence.Applied);
            Assert.Null(fixture.Task.LastVerification);

            var retry = new SweepReceiptDigestMetrics(TimeProvider.System);
            runner.SweepExitedProcesses(fixture.Kernel, fixture.GoalId, retry);
            Assert.Equal(1, retry.Attempts);
            Assert.Empty(retry.Deadlines);
            Assert.False(fixture.Task.LastVerification!.Succeeded);
            Assert.True(fixture.Task.CompletionBuildEvidence!.Applied);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(fixture.Root);
        }
    }

    [Fact]
    public void RefreshDefersOnScanDeadlineAfterBuildCompletes()
    {
        var fixture = new CompletionBuildEvidenceFixture();
        try
        {
            var runner = fixture.Runner();
            runner.RefreshLatestProcess(fixture.Kernel, fixture.GoalId, fixture.TaskId);
            var operationId = fixture.Task.CompletionBuildEvidence!.Id;
            fixture.Release();

            using (WorktreeScanDeadline.UseFactory((_, site) => site == nameof(WorktreeTreeDigest)
                ? WorktreeChangeSetScannerDeadlineTests.DeadlineAfter(2) : null))
            {
                runner.RefreshLatestProcess(fixture.Kernel, fixture.GoalId, fixture.TaskId);
            }

            Assert.Equal(operationId, fixture.Task.CompletionBuildEvidence!.Id);
            Assert.Equal(CompletionBuildEvidencePhase.Success, fixture.Task.CompletionBuildEvidence.Phase);
            Assert.False(fixture.Task.CompletionBuildEvidence.Applied);
            Assert.Null(fixture.Task.LastVerification);
            Assert.Equal(0, fixture.Stops);

            runner.RefreshLatestProcess(fixture.Kernel, fixture.GoalId, fixture.TaskId);
            Assert.True(fixture.Task.LastVerification!.Succeeded);
            Assert.True(fixture.Task.CompletionBuildEvidence!.Applied);
            Assert.Equal(1, fixture.Launches);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(fixture.Root);
        }
    }

    [Fact]
    public void OperationPollKeepsLiveChildWhenCandidateScanExpires()
    {
        var fixture = new CompletionBuildEvidenceFixture();
        try
        {
            var coordinator = fixture.Coordinator();
            fixture.Runner(coordinator).RefreshLatestProcess(fixture.Kernel, fixture.GoalId, fixture.TaskId);
            var operation = fixture.Task.CompletionBuildEvidence!;
            using var deadline = WorktreeScanDeadline.UseFactory((_, site) => site == nameof(WorktreeTreeDigest)
                ? WorktreeChangeSetScannerDeadlineTests.DeadlineAfter(2) : null);

            var observed = coordinator.Reconcile(fixture.Kernel, fixture.GoalId, fixture.TaskId,
                new(operation.WorktreeRoot, operation.Projects, OrchestratorBuildEvidenceCheck.DefaultTimeout),
                operation.WorkerProcess);

            Assert.Equal(operation.Id, observed.Id);
            Assert.Equal(CompletionBuildEvidencePhase.Pending, observed.Phase);
            Assert.Equal(CompletionBuildEvidencePhase.Pending, fixture.Task.CompletionBuildEvidence!.Phase);
            Assert.Equal(0, fixture.Stops);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(fixture.Root);
        }
    }
}
