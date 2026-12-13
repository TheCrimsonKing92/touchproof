using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static RemoteLaneTakeoverGateFixture;

[Xunit.Collection(TestCollections.GoalAcceptanceVerifier)]
[Xunit.Trait("Isolation", "GoalAcceptanceVerifier")]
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
            var resolution = new AcceptanceLaneToolResolution
            {
                DotnetPath = @"C:\executor\tools\dotnet.exe",
                GitPath = @"C:\executor\tools\git.exe",
                PwshPath = @"C:\executor\tools\pwsh.exe"
            };
            handle.Publish(scenario.RemoteResult(await executor.Submitted.Task, exit: 1) with { LaneToolResolution = resolution });
            await Event(localCancelled.Task, "local loser cancelled");
            var verdict = await Gate(gate);
            Assert.False(verdict.Passed);
            AssertWinningEvidence(verdict, await localReceipt.Task, scenario.Root, scenario.Journal(), scenario.Health(), remote: true);
            var failed = Assert.Single(verdict.Checks!, check => check.Name == Lane);
            Assert.NotEmpty(failed.FailingTestIdentities!);
            Assert.Contains(RemoteSelector, string.Join(" ", failed.FailingTestIdentities));
            Assert.Equal(resolution, failed.LaneToolResolution);

            var baseline = new FocusedEvidenceArmRunResult(FindingEvidenceArm.Baseline, "main",
                FindingEvidenceArmDisposition.Green, Accepted: true, Passed: true, "green",
                [new AcceptanceCheckResult(Lane, Passed: true, ExitCode: 0, OutputTail: null)]);
            var identities = failed.FailingTestIdentities!;
            var selectors = identities.Select(_ => RemoteSelector).ToArray();
            var attributed = AcceptanceFailureAttributionPlanner.AttachBaselineFailures(failed,
                new(identities, identities, []), selectors, new Dictionary<string, string> { [RemoteSelector] = Lane },
                baseline, identities.Count);
            Assert.All(attributed.FailingTestAttributions!, item => Assert.Equal(AcceptanceTestFailureOrigin.Introduced, item.Origin));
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
        Action<AcceptanceGateProgress>? progress = null, Action<string>? progressLine = null,
        bool confirmRemoteStart = false, bool submissionBeforeDiscardCheck = true)
    {
        using var scenario = Create(out var clock);
        var pendingSubmission = new TaskCompletionSource<RemoteLaneSubmission>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new FakeRemoteLaneExecutor { Submit = (_, _) => pendingSubmission.Task };
        scenario.Overrides.RemoteLaneExecutorForTests = executor;
        scenario.Overrides.OnRemoteLaneProgressLineForTests += progressLine;
        var handle = new FakeRemoteLaneExecutor.Handle(clock.GetUtcNow());
        var queuedHandle = new QueuedHandle(handle);
        RemoteLaneResult? lateResult = null;
        Task? startObservedBeforeDiscard = null;
        var started = Signal();
        var localDecided = Signal();
        var superseded = Signal();
        var discard = Signal();
        var releaseOtherLane = Signal();
        scenario.Overrides.OnRemoteLaneOutcomeForTests = (lane, outcome) =>
        {
            if (lane == Lane && outcome == RemoteLaneOutcomeCode.SupersededByLocal) superseded.TrySetResult();
        };
        scenario.BeforeLocal = (index, token) => index == 1 ? releaseOtherLane.Task.WaitAsync(token) : Task.CompletedTask;
        scenario.OnProgress = status =>
        {
            progress?.Invoke(status);
            if (status.CurrentTarget != Lane) return;
            if (status.Phase == "remote-shard-started") started.TrySetResult();
            if (status.Phase == "remote-lane-decided")
            {
                if (confirmRemoteStart) handle.Publish(lateResult!);
                else if (submissionBeforeDiscardCheck)
                {
                    ReturnLateSubmission();
                    startObservedBeforeDiscard = Event(queuedHandle.StartRead.Task, "late submission start read before discard check");
                }
                localDecided.TrySetResult();
                // Hold the decision callback before it cancels the remote wait. The test also awaits
                // this task so a missing event surfaces even if the progress reporter swallows the exception.
                startObservedBeforeDiscard?.GetAwaiter().GetResult();
            }
            if (status.Phase == "remote-lane-discard") discard.TrySetResult();
        };
        using var stop = new CancellationTokenSource();
        var gate = scenario.RunAsync(stop.Token);
        try
        {
            await Event(executor.Submitted.Task, "submission entered");
            Assert.False(started.Task.IsCompleted);
            lateResult = scenario.RemoteResult(await executor.Submitted.Task, exit: 1);
            if (confirmRemoteStart)
            {
                pendingSubmission.SetResult(new(queuedHandle));
                await Event(handle.Polled.Task, "queued handle polled");
                Assert.False(started.Task.IsCompleted);
                clock.Advance(50);
                queuedHandle.Start();
                await Event(started.Task, "remote start observed after submission returned");
                clock.Advance(750);
            }
            else clock.Advance(800);
            await Event(localDecided.Task, "local verdict settled before remote verdict");
            if (startObservedBeforeDiscard is not null) await startObservedBeforeDiscard;
            else if (!confirmRemoteStart)
            {
                await Event(superseded.Task, "coordinator recorded superseded lane with submission pending");
                Assert.False(started.Task.IsCompleted);
                ReturnLateSubmission();
            }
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

        void ReturnLateSubmission()
        {
            handle.Publish(lateResult!);
            queuedHandle.Start();
            pendingSubmission.SetResult(new(queuedHandle));
        }
    }

    private sealed class QueuedHandle(FakeRemoteLaneExecutor.Handle handle) : IRemoteLaneHandle
    {
        private volatile bool _hasStarted;
        internal TaskCompletionSource StartRead { get; } = Signal();

        public bool HasStartedExecution
        {
            get
            {
                var hasStarted = _hasStarted;
                if (hasStarted) StartRead.TrySetResult();
                return hasStarted;
            }
        }
        public DateTimeOffset? NewestHeartbeat => handle.NewestHeartbeat;
        public RemoteLaneResult? TryGetResult() => handle.TryGetResult();
        public void Abandon() => handle.Abandon();
        internal void Start() => _hasStarted = true;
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
