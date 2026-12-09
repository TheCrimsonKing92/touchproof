using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each goal has its own repository and receipt, and the scanner clock is flow-scoped.
public sealed class TerminalGoalSweepReceiptDigestTests
{
    [Theory]
    [InlineData(nameof(WorktreeTreeDigest), 2)]
    [InlineData("DispatchWorktreeCommitter.InspectGoalWorktreeCore", 1)]
    public void DeadlineOnFirstGoalStillSweepsSecondGoalAndEmitsEvent(string scanSite, int expectedDigests)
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
            var deadlineScanStarted = false;
            var launchedScanFallback = false;
            TerminalGoalSweepResult sweep;
            using (FixtureGitLaunchBudget.ObserveThreadStarts(start =>
            {
                if (deadlineScanStarted && start.WorkingDirectory == firstRoot &&
                    start.ArgumentList.Skip(GitCli.HardeningArguments.Count).FirstOrDefault() is "status" or "read-tree")
                    launchedScanFallback = true;
            }))
            {
                using (WorktreeScanDeadline.UseFactory((root, site) =>
                {
                    if (root != firstRoot || site != scanSite)
                        return null;

                    deadlineScanStarted = true;
                    return WorktreeChangeSetScannerDeadlineTests.DeadlineAfter(2);
                }))
                {
                    sweep = TerminalGoalSweep.Run(kernel, first.Root, TrunkBranchName.Default, dispatchRunner: runner);
                }

                Assert.True(deadlineScanStarted);
                Assert.False(launchedScanFallback);
                Assert.True(GitCli.Run(firstRoot, "status", "--short").Succeeded);
                Assert.True(launchedScanFallback);
            }

            string[] expectedRoots = expectedDigests == 2 ? [firstRoot, secondRoot] : [secondRoot];
            Assert.Equal(expectedRoots, digests);
            Assert.Null(kernel.GetTask(first.GoalId, first.TaskId).LastVerification);
            Assert.True(kernel.GetTask(second.GoalId, second.TaskId).LastVerification!.Succeeded);
            var line = Assert.Single(sweep.Events);
            Assert.Equal($"SWEEP_SCAN_DEADLINE kind=scan-deadline goal={first.GoalId.Value} task={first.TaskId.Value} " +
                $"dispatch={BackgroundDispatchRunner.BuildDispatchId(first.GoalId, first.TaskId, first.Task.LastDispatch!)} " +
                $"worktree={JsonSerializer.Serialize(firstRoot)} entries=2 elapsed_ms=60000", line);
            Assert.True(ConductProgressEventClassifier.TryClassify(line, out var kind, out var goalId));
            Assert.Equal("scan-deadline", kind);
            Assert.Equal(first.GoalId.Value, goalId);
            Assert.Equal(expectedDigests, sweep.ReceiptDigestCount);
            Assert.Contains($" sweep_receipt_digests={expectedDigests} sweep_receipt_digest_ms={sweep.ReceiptDigestDurationMs} ",
                TimingLine(sweep));

            var retry = TerminalGoalSweep.Run(kernel, first.Root, TrunkBranchName.Default, dispatchRunner: runner);
            Assert.True(kernel.GetTask(first.GoalId, first.TaskId).LastVerification!.Succeeded);
            Assert.Equal(1, retry.ReceiptDigestCount);
            Assert.Empty(retry.Events);

            var conductorSweep = retry.PreserveTerminalizationsFrom(sweep)
                .AppendProgressEvents(["remediation event"], ["unapplied exit event"], ["console code page event"]);
            Assert.Equal([line, "remediation event", "unapplied exit event", "console code page event"], conductorSweep.Events);
            Assert.Equal(sweep.ReceiptDigestDurationMs + retry.ReceiptDigestDurationMs, conductorSweep.ReceiptDigestDurationMs);
            Assert.Contains($" sweep_receipt_digests={expectedDigests + 1} sweep_receipt_digest_ms={conductorSweep.ReceiptDigestDurationMs} ",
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
    public void SweepExcludesNoBuildTargetProofFromReceiptTiming()
    {
        var fixture = new CompletionBuildEvidenceFixture(workerBuildProtocol1: true);
        var previousObserver = SweepReceiptDigestEvaluation.ComputationObserved.Value;
        try
        {
            var process = fixture.Task.LastProcess!;
            var root = process.WorkingDirectory;
            Assert.True(InfrastructureTestSupport.TryReadGitHeadInProcess(root, out var head));
            WorkerBuildProjectScope.Prepare(root, fixture.GoalId.Value, fixture.TaskId.Value, TrunkBranchName.Default);
            WorkerBuildScopeDispatchPreparation.RecordDispatchBaseCommit(fixture.Kernel, fixture.GoalId, fixture.Task, root, head);
            new SqliteOrchestratorStateRepository(fixture.StatePath).SaveAsync(fixture.Kernel).GetAwaiter().GetResult();

            const string changedPath = "feature.md";
            File.Delete(Path.Combine(root, WorkerBuildRequestFixture.Project));
            File.Delete(Path.Combine(root, WorkerBuildRequestFixture.Source));
            File.WriteAllText(Path.Combine(root, changedPath), "Feature documentation.");
            File.WriteAllText(process.StandardOutputPath, File.ReadAllText(process.StandardOutputPath)
                .Replace(WorkerBuildRequestFixture.Source, changedPath, StringComparison.Ordinal));
            var projectHome = Path.Combine(fixture.Root, "registered-project");
            Directory.CreateDirectory(projectHome);
            File.WriteAllText(Path.Combine(projectHome, "project-model.json"), """{"stack":"dotnet"}""");
            var runner = new BackgroundDispatchRunner(fixture.Clock, isStillRunning: _ => false,
                completionBuildEvidence: fixture.Coordinator(), resolveWorkerBuildReceiptPath: _ => fixture.ReceiptPath)
            {
                WorkerBuildInvocations = new WorkerBuildInvocationOperations(fixture.StatePath, fixture.Root,
                    fixture.Storage, projectHomeDirectory: projectHome, isNonHome: true)
            };
            var digests = new List<string>();
            SweepReceiptDigestEvaluation.ComputationObserved.Value = digests.Add;

            var sweep = TerminalGoalSweep.Run(fixture.Kernel, fixture.Root, TrunkBranchName.Default, dispatchRunner: runner);

            Assert.Equal(root, Assert.Single(digests));
            var verification = fixture.Task.LastVerification;
            Assert.NotNull(verification);
            Assert.True(verification.Succeeded, verification.StandardError);
            Assert.Contains("worker_build_target_selection=NotApplicable;", verification.StandardError);
            Assert.Equal(0, sweep.ReceiptDigestCount);
            Assert.Equal(0, sweep.ReceiptDigestDurationMs);
            Assert.Contains(" sweep_receipt_digests=0 sweep_receipt_digest_ms=0 ", TimingLine(sweep));
        }
        finally
        {
            SweepReceiptDigestEvaluation.ComputationObserved.Value = previousObserver;
            SharedTestSupport.RemoveTempDirectory(fixture.Root);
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
