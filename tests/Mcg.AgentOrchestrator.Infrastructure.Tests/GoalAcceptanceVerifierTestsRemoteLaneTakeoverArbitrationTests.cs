using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using static RemoteLaneTakeoverGateFixture;

[Xunit.Collection(TestCollections.GoalAcceptanceVerifier)]
public sealed class GoalAcceptanceVerifierTestsRemoteLaneTakeoverArbitrationTests
{
    private const string LocalSelector = "Lane0Tests.Executes";
    private const string RemoteSelector = "RetryEvidenceTests.IncludesFailures";

    [Fact]
    public async Task RemoteFailureArrivesFirst_CancelsLocalAndOwnsEvidence()
    {
        using var scenario = Create(out var clock);
        var localReceipt = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var localCancelled = Signal();
        scenario.BeforeLocal = async (index, token) =>
        {
            if (index != 0) return;
            using var registration = token.Register(() => localCancelled.TrySetResult());
            var directory = Path.Combine(scenario.LastAttemptFolder!, "local-takeovers", GoalAcceptanceVerifier.ShortHash(Lane));
            localReceipt.SetResult(PreReviewFocusedEvidenceVerifierTests.WriteMtpTrx(
                ["--results-directory", directory, "--report-trx-filename", "local-loser.trx"], LocalSelector));
            await localCancelled.Task;
            token.ThrowIfCancellationRequested();
        };
        var handle = new FakeRemoteLaneExecutor.Handle(clock.GetUtcNow());
        var executor = new FakeRemoteLaneExecutor { Submit = (_, _) => Task.FromResult(new RemoteLaneSubmission(handle)) };
        scenario.Overrides.RemoteLaneExecutorForTests = executor;
        using var stop = new CancellationTokenSource();
        var gate = scenario.RunAsync(stop.Token);
        try
        {
            await Event(handle.Polled.Task, "remote handle polled");
            clock.Advance(800);
            await Event(localReceipt.Task, "local takeover produced its TRX");
            handle.Publish(scenario.RemoteResult(await executor.Submitted.Task, exit: 1));
            await Event(localCancelled.Task, "local loser cancelled");
            var verdict = await Gate(gate);
            Assert.False(verdict.Passed);
            AssertWinningEvidence(verdict, await localReceipt.Task, scenario.Root, scenario.Journal(), scenario.Health(), remote: true);
            var failed = Assert.Single(verdict.Checks!, check => check.Name == Lane);
            Assert.NotEmpty(failed.FailingTestIdentities!);
            Assert.Contains(RemoteSelector, string.Join(" ", failed.FailingTestIdentities));
        }
        finally { await stop.CancelAsync(); await Drain(gate); }
    }

    [Fact]
    public async Task LocalVerdictArrivesFirst_DiscardsLateRemoteResult()
    {
        var verdict = await CompleteWithLateRemoteAsync();
        Assert.True(verdict.Passed);
    }

    internal static async Task<AcceptanceVerificationResult> CompleteWithLateRemoteAsync(
        Action<AcceptanceGateProgress>? progress = null)
    {
        using var scenario = Create(out var clock);
        var pendingSubmission = new TaskCompletionSource<RemoteLaneSubmission>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new FakeRemoteLaneExecutor { Submit = (_, _) => pendingSubmission.Task };
        scenario.Overrides.RemoteLaneExecutorForTests = executor;
        var localDecided = Signal();
        var discard = Signal();
        var releaseOtherLane = Signal();
        scenario.BeforeLocal = (index, token) => index == 1 ? releaseOtherLane.Task.WaitAsync(token) : Task.CompletedTask;
        scenario.OnProgress = status =>
        {
            progress?.Invoke(status);
            if (status.CurrentTarget != Lane) return;
            if (status.Phase == "remote-lane-decided") localDecided.TrySetResult();
            if (status.Phase == "remote-lane-discard") discard.TrySetResult();
        };
        using var stop = new CancellationTokenSource();
        var gate = scenario.RunAsync(stop.Token);
        try
        {
            await Event(executor.Submitted.Task, "assignment submitted");
            clock.Advance(800);
            await Event(localDecided.Task, "local verdict settled before remote reply");
            var handle = new FakeRemoteLaneExecutor.Handle(clock.GetUtcNow());
            var lateResult = scenario.RemoteResult(await executor.Submitted.Task, exit: 1);
            handle.Publish(lateResult);
            pendingSubmission.SetResult(new(handle));
            await Event(discard.Task, "late remote verdict discarded");
            await Event(handle.Abandoned.Task, "late handle abandoned");
            releaseOtherLane.SetResult();
            var verdict = await Gate(gate);
            AssertWinningEvidence(verdict, Assert.Single(lateResult.TestResultPaths), scenario.Root, scenario.Journal(), scenario.Health(), remote: false);
            return verdict;
        }
        finally
        {
            pendingSubmission.TrySetCanceled();
            await stop.CancelAsync();
            await Drain(gate);
        }
    }

    private static void AssertWinningEvidence(AcceptanceVerificationResult verdict, string loserTrx, string worktree,
        IReadOnlyList<PartitionVerdictJournalEntry> journal, IReadOnlyList<RemoteExecutorHealthRecord> health, bool remote)
    {
        var lane = Assert.Single(verdict.Checks!, check => check.Name == Lane);
        Assert.Equal(remote, (lane.ResultSummary ?? "").StartsWith("remote-executor=", StringComparison.Ordinal));
        var trx = Assert.Single(lane.TestResultPaths!);
        Assert.True(File.Exists(trx));
        Assert.True(lane.TrxFailureProjectionValidated);
        Assert.NotNull(NormalizedGateResultStep.ReadProjection(trx));
        Assert.Contains(trx, verdict.TestResultPaths!);
        Assert.Equal(remote, trx.Contains("remote-lanes", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(verdict.TestResultPaths!, path => path.Contains(remote ? "local-takeovers" : "remote-lanes",
            StringComparison.OrdinalIgnoreCase) && path != trx);
        var (gateEvidence, _, _) = GateTestObligationEvaluator.ReadSelectorEvidence([LocalSelector, RemoteSelector],
            new("gate-verdict", DateTimeOffset.UnixEpoch, verdict.TestResultPaths!, null), worktree);
        Assert.Equal((remote ? 0 : 1, 0, !remote), (gateEvidence[0].Passed, gateEvidence[0].Failed, gateEvidence[0].Satisfied));
        Assert.Equal((0, remote ? 1 : 0, false), (gateEvidence[1].Passed, gateEvidence[1].Failed, gateEvidence[1].Satisfied));

        // The losing TRX is readable and would change the obligation evidence if included.
        var (loserEvidence, _, _) = GateTestObligationEvaluator.ReadSelectorEvidence([remote ? LocalSelector : RemoteSelector],
            new("loser-control", DateTimeOffset.UnixEpoch, [loserTrx], null), worktree);
        var loser = Assert.Single(loserEvidence);
        Assert.Equal((remote ? 1 : 0, remote ? 0 : 1, remote), (loser.Passed, loser.Failed, loser.Satisfied));

        var row = Assert.Single(journal, row => row.PartitionId == "lane-0" && row.Operation == "acceptance:partition-verdict");
        Assert.Contains(remote ? "verdict_source=remote_first_run" : "verdict_source=first_run", row.Detail!);
        Assert.DoesNotContain(health, entry => entry.Lane == Lane && entry.Outcome == RemoteLaneOutcomeCode.LateAfterFallback);
    }
}
