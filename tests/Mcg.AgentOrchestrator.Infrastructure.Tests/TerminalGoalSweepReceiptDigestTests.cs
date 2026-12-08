using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each goal has its own repository and receipt, and the scanner clock is flow-scoped.
public sealed class TerminalGoalSweepReceiptDigestTests
{
    [Fact]
    public void DeadlineOnFirstGoalStillSweepsSecondGoalAndEmitsEvent()
    {
        var first = new CompletionBuildEvidenceFixture();
        var second = new CompletionBuildEvidenceFixture();
        var previousObserver = SweepReceiptDigestEvaluation.ComputationObserved.Value;
        try
        {
            first.WriteReceipt(["src/Feature/Feature.csproj"]);
            second.WriteReceipt(["src/Feature/Feature.csproj"]);
            var firstRoot = first.Task.LastProcess!.WorkingDirectory;
            var secondRoot = second.Task.LastProcess!.WorkingDirectory;
            var snapshot = first.Kernel.ExportSnapshot();
            var combined = snapshot with { Goals = [.. snapshot.Goals, .. second.Kernel.ExportSnapshot().Goals] };
            var kernel = AgentOrchestratorKernel.FromSnapshot(combined, first.Clock);
            first.Kernel = kernel;
            var runner = new BackgroundDispatchRunner(first.Clock, isStillRunning: _ => false,
                completionBuildEvidence: first.Coordinator(),
                resolveWorkerBuildReceiptPath: goal => goal == first.GoalId ? first.ReceiptPath : second.ReceiptPath);
            var digests = new List<string>();
            SweepReceiptDigestEvaluation.ComputationObserved.Value = digests.Add;
            TerminalGoalSweepResult sweep;
            using (WorktreeScanDeadline.UseFactory((root, site) =>
                root == firstRoot && site == nameof(WorktreeTreeDigest)
                    ? WorktreeChangeSetScannerDeadlineTests.DeadlineAfter(2) : null))
            {
                sweep = TerminalGoalSweep.Run(kernel, first.Root, TrunkBranchName.Default, dispatchRunner: runner);
            }

            Assert.Equal([firstRoot, secondRoot], digests);
            Assert.Null(kernel.GetTask(first.GoalId, first.TaskId).LastVerification);
            Assert.True(kernel.GetTask(second.GoalId, second.TaskId).LastVerification!.Succeeded);
            var line = Assert.Single(sweep.Events);
            Assert.Equal($"SWEEP_SCAN_DEADLINE kind=scan-deadline goal={first.GoalId.Value} task={first.TaskId.Value} " +
                $"dispatch={BackgroundDispatchRunner.BuildDispatchId(first.GoalId, first.TaskId, first.Task.LastDispatch!)} " +
                $"worktree={JsonSerializer.Serialize(firstRoot)} entries=2 elapsed_ms=60000", line);
            Assert.True(ConductProgressEventClassifier.TryClassify(line, out var kind, out var goalId));
            Assert.Equal("scan-deadline", kind);
            Assert.Equal(first.GoalId.Value, goalId);
            Assert.Equal(2, sweep.ReceiptDigestCount);
            Assert.Contains($" sweep_receipt_digests=2 sweep_receipt_digest_ms={sweep.ReceiptDigestDurationMs} ", TimingLine(sweep));

            var retry = TerminalGoalSweep.Run(kernel, first.Root, TrunkBranchName.Default, dispatchRunner: runner);
            Assert.True(kernel.GetTask(first.GoalId, first.TaskId).LastVerification!.Succeeded);
            Assert.Equal(1, retry.ReceiptDigestCount);
            Assert.Empty(retry.Events);

            var conductorSweep = retry.PreserveTerminalizationsFrom(sweep)
                .AppendProgressEvents(["remediation event"], ["unapplied exit event"], ["console code page event"]);
            Assert.Equal([line, "remediation event", "unapplied exit event", "console code page event"], conductorSweep.Events);
            Assert.Equal(sweep.ReceiptDigestDurationMs + retry.ReceiptDigestDurationMs, conductorSweep.ReceiptDigestDurationMs);
            Assert.Contains($" sweep_receipt_digests=3 sweep_receipt_digest_ms={conductorSweep.ReceiptDigestDurationMs} ",
                TimingLine(conductorSweep));
        }
        finally
        {
            SweepReceiptDigestEvaluation.ComputationObserved.Value = previousObserver;
            SharedTestSupport.RemoveTempDirectory(first.Root);
            SharedTestSupport.RemoveTempDirectory(second.Root);
        }
    }

    [Fact]
    public void SweepPhaseTimingFormatsTotalsAndDefaultsToZero()
    {
        var result = new TerminalGoalSweepResult([]) { ReceiptDigestCount = 3, ReceiptDigestDurationMs = 127 };
        Assert.Contains(" sweep_receipt_digests=3 sweep_receipt_digest_ms=127 ", TimingLine(result));
        Assert.Contains(" sweep_receipt_digests=0 sweep_receipt_digest_ms=0 ", TimingLine(null));
    }

    private static string TimingLine(TerminalGoalSweepResult? result) =>
        ConductorBatchLoop.FormatPhaseTiming(1, "sweep", TimeSpan.Zero,
            TerminalGoalSweepRunTiming.FormatSweepCacheDetail(result, new Dictionary<string, long>()));
}
