using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

[Collection(TestCollections.DotnetBuildSlots)]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class PassedReceiptReplayVerdictTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    private const string Branch = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Main = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Prior = "cccccccccccccccccccccccccccccccccccccccc";
    private const string Changed = "dddddddddddddddddddddddddddddddddddddddd";
    private const double VerifierElapsedMilliseconds = 1_500.25;
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Conservative with { AcceptanceWidth = 1 };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void BindingRefreshOnUnchangedPairReusesReceiptWithoutVerifier()
    {
        using var scene = new Scene(journalBindingHold: true);
        using var census = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
        scene.AssertPendingBindings();

        var decision = scene.EvaluateLaunch();

        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, decision.Kind);
        Assert.Equal(scene.Receipt.AttemptId, decision.Attempt.AttemptId);
        Assert.True(decision.Run?.Acceptance?.Passed);
        scene.AssertPendingBindings();

        scene.Driver.BeginTick(scene.Kernel, 0);
        new ConductorBatchLoop().Run(scene.Kernel, scene.Driver, Policy, NoStopPath(), maxIterations: 1,
            onlyGoalId: scene.Goal.Id.Value);

        Assert.Equal(0, scene.VerifierInvocations);
        Assert.Equal(1, scene.AttemptCount);
        Assert.Equal(1, scene.Landings);
        var receipt = scene.ReadLatest();
        Assert.Equal(scene.Receipt.AttemptId, receipt.AttemptId);
        Assert.True(receipt.CompletedAt!.Value > receipt.StartedAt);
        var measurement = Assert.IsType<GateReceiptRepeatRunMeasurement>(decision.RepeatRunMeasurement);
        Assert.Equal(receipt.AttemptId, measurement.AttemptId);
        Assert.Equal(0, measurement.VerifierInvocations);
        Assert.Equal(0d, measurement.OccupiedGateMilliseconds);
        Assert.Empty(scene.ReadEvents("gate-receipt-repeat-run-completed"));
        Assert.All(scene.Bindings, item =>
        {
            Assert.Equal(CriterionEvidenceState.Satisfied, item.State);
            Assert.Equal(Branch, item.CandidateSha);
            Assert.Equal($"full-acceptance:{Branch}", item.ReceiptId);
            Assert.Contains(scene.Receipt.AttemptId, item.Detail, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("replay-context")]
    [InlineData("branch-head")]
    [InlineData("main-head")]
    [InlineData("scope-paths")]
    [InlineData("result-text")]
    [InlineData("missing-result")]
    [InlineData("missing-trx")]
    [InlineData("failing-trx")]
    [InlineData("gate-obligation")]
    public void SingleChangedProofInputLaunchesFreshAttemptAndLogsPredicate(string change)
    {
        using var scene = new Scene();
        var expected = scene.ChangeProofInput(change);

        var decision = scene.EvaluateLaunch();

        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, decision.Kind);
        Assert.True(decision.Run?.Acceptance?.Passed);
        Assert.NotEqual(scene.Receipt.AttemptId, decision.Attempt.AttemptId);
        Assert.Equal(2, scene.AttemptCount);
        Assert.Equal(1, scene.VerifierInvocations);
        var item = Assert.Single(scene.ReadRejections());
        Assert.Equal(scene.Goal.Id.Value, item.GoalId);
        using var detail = JsonDocument.Parse(item.Detail);
        var fields = detail.RootElement;
        Assert.Equal(decision.Attempt.AttemptId, fields.GetProperty("attempt").GetString());
        Assert.Equal(scene.Receipt.AttemptId, fields.GetProperty("priorAttempt").GetString());
        Assert.Equal(expected.Predicate.ToString(), fields.GetProperty("predicate").GetString());
        Assert.Equal(expected.Expected, fields.GetProperty("expected").GetString());
        Assert.Equal(expected.Actual, fields.GetProperty("actual").GetString());
        Assert.Equal(expected.Path, fields.GetProperty("path").GetString());
        Assert.Equal($"evidence:{decision.Attempt.AttemptId}:replay-rejection", item.EventId);

        var stored = scene.ReadLatest();
        Assert.Equal(decision.Attempt.AttemptId, stored.AttemptId);
        Assert.Equal(VerifierElapsedMilliseconds, AssertRepeatRun(scene, stored));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RestartRecoversRepeatRunFromStoredLinkAndRecordsItOnce(bool passed)
    {
        using var scene = new Scene();
        scene.ChangeProofInput("replay-context");
        var gate = new ConductorParallelAcceptanceAttemptCompletionGateForTests();
        var launchCoordinator = scene.CreateCoordinator(gate);

        var started = scene.EvaluateLaunch(launchCoordinator, verifierPassed: passed);

        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Started, started.Kind);
        Assert.Equal(1, gate.HeldCount);
        Assert.Equal(0, scene.VerifierInvocations);
        var interruptedCoordinator = scene.CreateCoordinator(gate,
            beforeRequiredEventDrain: () => throw new IOException("Repeat-run event append interrupted."));
        var pending = scene.ReadLatest(interruptedCoordinator);
        Assert.Equal(started.Attempt.AttemptId, pending.AttemptId);
        Assert.Equal(scene.Receipt.AttemptId, pending.ReplayRejectedPriorAttemptId);
        Assert.Null(pending.CompletedAt);
        Assert.Empty(scene.ReadEvents("gate-receipt-repeat-run-completed"));

        gate.CompleteAllForTests();

        Assert.Equal(1, scene.VerifierInvocations);
        Assert.Empty(scene.ReadEvents("gate-receipt-repeat-run-completed"));
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Running,
            scene.EvaluateLaunch(interruptedCoordinator).Kind);
        var stored = scene.ReadLatest(interruptedCoordinator);
        Assert.Equal(pending.AttemptId, stored.AttemptId);
        Assert.Equal(pending.ReplayRejectedPriorAttemptId, stored.ReplayRejectedPriorAttemptId);
        Assert.NotNull(stored.CompletedAt);
        Assert.Null(stored.ReconciledAt);
        Assert.Empty(scene.ReadEvents("gate-receipt-repeat-run-completed"));

        var restarted = scene.CreateCoordinator(gate);
        var completed = scene.EvaluateLaunch(restarted);

        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, completed.Kind);
        Assert.Equal(stored.AttemptId, completed.Attempt.AttemptId);
        Assert.Equal(passed, completed.Run?.Acceptance?.Passed);
        Assert.True(AssertRepeatRun(scene, stored) >= 0);

        var reobserved = scene.EvaluateLaunch(scene.CreateCoordinator(gate));
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, reobserved.Kind);
        Assert.Equal(stored.AttemptId, reobserved.Attempt.AttemptId);
        AssertRepeatRun(scene, stored);
        Assert.Equal(1, scene.VerifierInvocations);
        Assert.Equal(2, scene.AttemptCount);
    }

    [Fact]
    public void SupersededAttemptWithVerifierResultRecordsRepeatRunOnce()
    {
        using var scene = new Scene();
        scene.ChangeProofInput("replay-context");
        var gate = new ConductorParallelAcceptanceAttemptCompletionGateForTests();
        var coordinator = scene.CreateCoordinator(gate);
        var started = scene.EvaluateLaunch(coordinator);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Started, started.Kind);
        Assert.True(coordinator.RequestSupersededMainStop(started.Attempt, Changed));
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Running,
            coordinator.ObserveExistingAttempt(started.Attempt, scene.Candidate).Kind);
        Assert.Empty(scene.ReadEvents("gate-receipt-repeat-run-completed"));

        gate.CompleteAllForTests();

        Assert.Equal(1, scene.VerifierInvocations);
        var restarted = scene.CreateCoordinator(gate);
        var stored = scene.ReadLatest(restarted);
        Assert.Equal(started.Attempt.AttemptId, stored.AttemptId);
        Assert.Equal(Changed, stored.SupersedingMainHeadSha);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, stored.Outcome);

        var completed = restarted.ObserveExistingAttempt(stored, scene.Candidate);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, completed.Kind);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Faulted, completed.Attempt.Outcome);
        Assert.True(Assert.IsType<AcceptanceExecutionIdentityChangedException>(completed.Run?.Exception).IsChangedIdentity);
        Assert.Equal(VerifierElapsedMilliseconds, AssertRepeatRun(scene, stored));

        var reobserved = scene.CreateCoordinator(gate).ObserveExistingAttempt(stored, scene.Candidate);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, reobserved.Kind);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Faulted, reobserved.Attempt.Outcome);
        AssertRepeatRun(scene, stored);
        Assert.Equal(2, scene.AttemptCount);
    }

    [Fact]
    public void SupersededAttemptRecoversPublishedVerifierResultAfterRestart()
    {
        using var scene = new Scene();
        scene.ChangeProofInput("replay-context");
        var gate = new ConductorParallelAcceptanceAttemptCompletionGateForTests();
        ConductorParallelAcceptanceAttemptDecision? recovered = null;
        var coordinator = scene.CreateCoordinator(gate, resultPublishedForTests: published =>
        {
            var restarted = scene.CreateCoordinator(gate, isProcessAlive: _ => false);
            var pending = scene.ReadLatest(restarted);
            Assert.Equal(published.AttemptId, pending.AttemptId);
            Assert.Equal(Changed, pending.SupersedingMainHeadSha);
            Assert.Equal(scene.Receipt.AttemptId, pending.ReplayRejectedPriorAttemptId);
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, pending.Outcome);
            Assert.Null(pending.CompletedAt);
            Assert.False(pending.ReplayRejectedVerifierResultRecorded);
            Assert.True(File.Exists(pending.ResultPath));
            Assert.False(File.Exists(pending.ExitCodePath));
            recovered = restarted.ObserveExistingAttempt(pending, scene.Candidate);
        });
        var started = scene.EvaluateLaunch(coordinator, verifierPassed: false);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Started, started.Kind);
        Assert.True(coordinator.RequestSupersededMainStop(started.Attempt, Changed));

        gate.CompleteAllForTests();

        var completed = Assert.IsType<ConductorParallelAcceptanceAttemptDecision>(recovered);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, completed.Kind);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Faulted, completed.Attempt.Outcome);
        Assert.True(Assert.IsType<AcceptanceExecutionIdentityChangedException>(completed.Run?.Exception).IsChangedIdentity);
        Assert.Equal(started.Attempt.AttemptId, completed.Attempt.AttemptId);
        Assert.Equal(1, scene.VerifierInvocations);

        var nextCoordinator = scene.CreateCoordinator(gate, isProcessAlive: _ => false);
        var stored = scene.ReadLatest(nextCoordinator);
        Assert.True(stored.ReplayRejectedVerifierResultRecorded);
        Assert.Equal(VerifierElapsedMilliseconds, AssertRepeatRun(scene, stored));
        var reobserved = nextCoordinator.ObserveExistingAttempt(stored, scene.Candidate);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, reobserved.Kind);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Faulted, reobserved.Attempt.Outcome);
        AssertRepeatRun(scene, stored);
        Assert.Equal(2, scene.AttemptCount);
    }

    [Fact]
    public void DurableEarlyCompletionDoesNotReportVerifierWork()
    {
        using var scene = new Scene();
        scene.ChangeProofInput("replay-context");
        var coordinator = scene.CreateCoordinator(tryRunPreSlot: (candidate, policy) =>
            ConductorParallelAcceptanceRunResult.Early(candidate,
                new ConductorAdvanceResult(candidate.Goal.Id.Value, candidate.GoalPrefix, policy.Name,
                    new ConductorAdvanceOutcome.Done(GoalLifecycleState.Verified))));

        var early = scene.EvaluateLaunch(coordinator);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, early.Kind);
        Assert.NotNull(early.Run?.EarlyResult);
        Assert.Equal(scene.Receipt.AttemptId, early.Attempt.ReplayRejectedPriorAttemptId);
        Assert.Empty(scene.ReadEvents("gate-receipt-repeat-run-completed"));

        File.Delete(early.Attempt.ResultPath);
        var recovered = scene.EvaluateLaunch(scene.CreateCoordinator());
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, recovered.Kind);
        Assert.Equal(early.Attempt.AttemptId, recovered.Attempt.AttemptId);
        Assert.Equal(0, scene.VerifierInvocations);
        Assert.Equal(2, scene.AttemptCount);
        Assert.Empty(scene.ReadEvents("gate-receipt-repeat-run-completed"));
    }

    private static double AssertRepeatRun(Scene scene, ConductorParallelAcceptanceAttempt stored)
    {
        Assert.Equal(scene.Receipt.AttemptId, stored.ReplayRejectedPriorAttemptId);
        var completedAt = stored.CompletedAt!.Value;
        var item = Assert.Single(scene.ReadEvents("gate-receipt-repeat-run-completed"));
        Assert.Equal(scene.Goal.Id.Value, item.GoalId);
        Assert.Equal($"evidence:{stored.AttemptId}:repeat-run", item.EventId);
        using var detail = JsonDocument.Parse(item.Detail);
        var fields = detail.RootElement;
        Assert.Equal(stored.AttemptId, fields.GetProperty("attemptId").GetString());
        Assert.Equal(scene.Receipt.AttemptId, fields.GetProperty("priorAttemptId").GetString());
        Assert.Equal(1, fields.GetProperty("verifierInvocations").GetInt32());
        var occupiedGateMilliseconds = fields.GetProperty("occupiedGateMilliseconds").GetDouble();
        Assert.Equal((completedAt - stored.StartedAt).TotalMilliseconds, occupiedGateMilliseconds);
        return occupiedGateMilliseconds;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("replay-context")]
    [InlineData("branch-head")]
    [InlineData("main-head")]
    [InlineData("scope-paths")]
    [InlineData("result-text")]
    [InlineData("missing-result")]
    [InlineData("missing-trx")]
    [InlineData("failing-trx")]
    [InlineData("gate-obligation")]
    public void LaunchAndLandingPathsAgreeOnEveryFixture(string? change)
    {
        using var launch = new Scene();
        using var landing = new Scene();
        var expected = change is null ? null : launch.ChangeProofInput(change);
        if (change is not null)
            landing.ChangeProofInput(change);

        var launchDecision = launch.EvaluateLaunch();
        var applies = 0;
        landing.Coordinator.ReplayPassedReconciledReceipt(landing.Candidate, _ =>
            {
                applies++;
                return null;
            },
            decision => AcceptanceCriterionEvidence.RecordExactReplayEvidence(landing.Goal, decision.Attempt,
                (landing.Candidate.BranchHeadSha, landing.Candidate.MainHeadSha), landing.Kernel));

        var (launchPath, launchVerdict) = Assert.Single(launch.Verdicts);
        var (landingPath, landingVerdict) = Assert.Single(landing.Verdicts);
        Assert.Equal("launch", launchPath);
        Assert.Equal("landing", landingPath);
        Assert.Equal(expected is null, launchVerdict.Replayable);
        Assert.Equal(launchVerdict.Replayable, landingVerdict.Replayable);
        Assert.Equal(expected?.Predicate, launchVerdict.Failure?.Predicate);
        Assert.Equal(launchVerdict.Failure?.Predicate, landingVerdict.Failure?.Predicate);
        Assert.Equal(launchVerdict.Replayable, launchDecision.Attempt.AttemptId == launch.Receipt.AttemptId);
        Assert.Equal(landingVerdict.Replayable ? 1 : 0, applies);
        Assert.Equal(1, landing.AttemptCount);
        Assert.Equal(0, landing.VerifierInvocations);
    }

    private sealed class Scene : IDisposable
    {
        private const string Provenance = "operator binding";
        private readonly string _root = CreateTempDirectory("mcg-passed-receipt");
        private readonly string[] _trxPaths;
        private readonly string _eventPath;
        private readonly string _attemptsRoot;
        private DateTimeOffset _clock = DateTimeOffset.UtcNow;
        public AgentOrchestratorKernel Kernel { get; } = new();
        public Goal Goal { get; }
        public ConductorParallelAcceptanceCandidate Candidate { get; private set; }
        public ConductorParallelAcceptanceAttemptCoordinator Coordinator { get; }
        public ConductorParallelAcceptanceAttempt Receipt { get; }
        public ConductorDriver Driver { get; }
        public List<(string Path, PassedReceiptReplayVerdict Verdict)> Verdicts { get; } = [];
        public int VerifierInvocations { get; private set; }
        public int Landings { get; private set; }
        public int AttemptCount => Directory.GetFiles(Path.GetDirectoryName(Receipt.MetadataPath)!, "*.attempt.json").Length;
        public CriterionEvidenceObligation[] Bindings => Goal.CriterionEvidenceObligations
            .Where(item => item.Owner == CriterionEvidenceOwner.Acceptance).OrderBy(item => item.CriterionIndex).ToArray();

        public Scene(bool journalBindingHold = false)
        {
            Goal = CreateVerifiedSimpleGoal(Kernel, "Replay a receipt after repairing exact-candidate bindings");
            var criteria = Enumerable.Range(1, 8).Select(index => $"Full-gate behavior {index}").ToArray();
            Kernel.RecordGoalRefinement(Goal.Id, new RefinedSpec(Goal.Objective,
                criteria, VerificationClass.TestVerifiable, [], []));
            for (var index = 0; index < criteria.Length; index++)
            {
                var obligation = Bind(index, Prior);
                Kernel.RecordCriterionEvidence(Goal.Id, obligation.Id, obligation.Owner, Prior,
                    $"prior-proof-{index}", obligation.RequiredScope, true, "prior full gate");
            }
            Candidate = ConductorParallelAcceptanceCandidate.Create(Goal, 0, ["src/replay.txt"], Branch, Main);
            var artifacts = Path.Combine(_root, ".orchestrator");
            Directory.CreateDirectory(artifacts);
            _trxPaths = [Path.Combine(artifacts, "first.trx"), Path.Combine(artifacts, "second.trx")];
            foreach (var path in _trxPaths)
                WriteTrx(path, passed: true);
            _eventPath = Path.Combine(artifacts, "conduct.jsonl");
            _attemptsRoot = Path.Combine(artifacts, "acceptance-gate-attempts");
            Coordinator = CreateCoordinator(journalBindingHold: journalBindingHold);
            var seed = Coordinator.Evaluate(Candidate, Policy, (candidate, _, _, _, _) =>
            {
                _clock = _clock.AddMilliseconds(VerifierElapsedMilliseconds);
                return ConductorParallelAcceptanceRunResult.Accepted(candidate, PassingSummary(candidate));
            });
            Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, seed.Kind);
            Coordinator.MarkReconciled(seed.Attempt);
            Receipt = ReadLatest();
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, Receipt.Outcome);
            Assert.NotNull(Receipt.ReconciledAt);
            Assert.Equal(Hash(File.ReadAllText(Receipt.ResultPath)), Receipt.ReplayResultFingerprint);
            if (journalBindingHold)
            {
                Assert.NotNull(AcceptanceCriterionEvidence.RecordAndCreateHold(Goal, Branch, Kernel,
                    TrunkBranchName.Default, _root, currentHeadSha: Branch, passedMainSha: Main, attemptId: Receipt.AttemptId));
                Assert.Equal(Receipt.AttemptId, Assert.Single(GoalOperationJournal.ReadRefusedCarryHolds(_root, Goal.Id)).AttemptId);
            }
            for (var index = 0; index < criteria.Length; index++)
                Bind(index, Branch);
            AssertPendingBindings();
            Assert.Equal(Receipt.ReplayContextFingerprint,
                ConductorParallelAcceptanceAttemptCoordinator.BuildReplayContextFingerprint(Goal));

            Driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                runAcceptanceWithSlot: (_, _) => RunVerifier(Candidate),
                land: goal =>
                {
                    Landings++;
                    return new LandingResult(goal.Id.Value, goal.Id.Value[..8], new LandingDecision.Promote(), "integration", true, "Landed");
                },
                getLandingFileScopes: _ => Candidate.ScopePaths,
                parallelAcceptanceAttemptCoordinator: Coordinator,
                resolveAcceptanceHeads: _ => (Candidate.BranchHeadSha, Candidate.MainHeadSha),
                executionDirectory: _root);
            Driver.OverrideOwnerReviewHoldForTests(CollaborationItemStore.ForDirectory(artifacts),
                (_, _) => { }, (_, _) => "review", Kernel);
        }

        public void AssertPendingBindings()
        {
            Assert.Equal(8, Bindings.Length);
            Assert.All(Bindings, item =>
            {
                Assert.Equal(CriterionEvidenceState.Pending, item.State);
                Assert.Equal(Branch, item.ExpectedCandidateSha);
                Assert.Null(item.CandidateSha);
                Assert.Equal(Prior, Assert.Single(item.PriorReceipts!).CandidateSha);
            });
        }

        public ConductorParallelAcceptanceAttemptCoordinator CreateCoordinator(
            ConductorParallelAcceptanceAttemptCompletionGateForTests? completionGate = null,
            bool journalBindingHold = false,
            Action? beforeRequiredEventDrain = null,
            ConductorParallelAcceptanceTryRunPreSlot? tryRunPreSlot = null,
            Func<int, bool>? isProcessAlive = null,
            Action<ConductorParallelAcceptanceAttempt>? resultPublishedForTests = null) =>
            new(_attemptsRoot, TrunkBranchName.Default, executionDirectory: journalBindingHold ? _root : null,
                utcNow: () => _clock, isProcessAlive: isProcessAlive ?? (_ => true), runInline: completionGate is null,
                tryRunPreSlot: tryRunPreSlot, attemptCompletionGateForTests: completionGate,
                acquireStableSlotLease: (_, _) => null,
                conductEventLogWriter: new ConductEventLogWriter(_eventPath, beforeRequiredEventDrain: beforeRequiredEventDrain),
                resultPublishedForTests: resultPublishedForTests,
                replayVerdictObservedForTests: (path, verdict) => Verdicts.Add((path, verdict)));

        public ConductorParallelAcceptanceAttemptDecision EvaluateLaunch(
            ConductorParallelAcceptanceAttemptCoordinator? coordinator = null, bool verifierPassed = true) =>
            (coordinator ?? Coordinator).Evaluate(Candidate, Policy, (candidate, _, _, _, _) =>
                ConductorParallelAcceptanceRunResult.Accepted(candidate, RunVerifier(candidate) with { Passed = verifierPassed }));

        public ConductorParallelAcceptanceAttempt ReadLatest(ConductorParallelAcceptanceAttemptCoordinator? coordinator = null) =>
            Assert.IsType<ConductorParallelAcceptanceAttempt>((coordinator ?? Coordinator).TryReadLatest(Goal.Id.Value));

        public IEnumerable<ConductEventRecord> ReadRejections() =>
            ReadEvents("gate-receipt-replay-rejected");

        public IEnumerable<ConductEventRecord> ReadEvents(string eventKind) =>
            File.Exists(_eventPath)
                ? File.ReadLines(_eventPath).Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, JsonOptions)!)
                    .Where(item => item.EventKind == eventKind)
                : [];

        public PassedReceiptReplayVerdict.Rejection ChangeProofInput(string change)
        {
            switch (change)
            {
                case "replay-context":
                    File.WriteAllText(Receipt.MetadataPath, JsonSerializer.Serialize(
                        Receipt with { ReplayContextFingerprint = Changed }, JsonOptions));
                    return new(PassedReceiptReplayPredicate.ReplayContextFingerprint, Receipt.ReplayContextFingerprint!, Changed);
                case "branch-head":
                    Candidate = Candidate with { BranchHeadSha = Changed };
                    return new(PassedReceiptReplayPredicate.BranchHead, Changed, Branch);
                case "main-head":
                    Candidate = Candidate with { MainHeadSha = Changed };
                    return new(PassedReceiptReplayPredicate.MainHead, Changed, Main);
                case "scope-paths":
                    var original = JsonSerializer.Serialize(Candidate.ScopePaths);
                    Candidate = ConductorParallelAcceptanceCandidate.Create(Goal, 0, ["src/other.txt"], Branch, Main);
                    return new(PassedReceiptReplayPredicate.ScopePaths, JsonSerializer.Serialize(Candidate.ScopePaths), original);
                case "result-text":
                    File.AppendAllText(Receipt.ResultPath, " ");
                    return new(PassedReceiptReplayPredicate.ResultIntegrityHash, Receipt.ReplayResultFingerprint!,
                        Hash(File.ReadAllText(Receipt.ResultPath)), Receipt.ResultPath);
                case "missing-result":
                    File.Delete(Receipt.ResultPath);
                    return new(PassedReceiptReplayPredicate.ResultFileAvailable, "readable result file", "missing", Receipt.ResultPath);
                case "missing-trx":
                    File.Delete(_trxPaths[1]);
                    return new(PassedReceiptReplayPredicate.TrxReceipt, "passing TRX", "missing-trx", _trxPaths[1]);
                case "failing-trx":
                    WriteTrx(_trxPaths[1], passed: false);
                    return new(PassedReceiptReplayPredicate.TrxReceipt, "passing TRX", "failing-trx", _trxPaths[1]);
                case "gate-obligation":
                    var item = Bindings[0];
                    Kernel.RecordCriterionEvidence(Goal.Id, item.Id, item.Owner, Branch,
                        "rejected-gate-evidence", item.RequiredScope, false, "full-gate evidence rejected");
                    Assert.Equal(CriterionEvidenceState.Failed, Bindings[0].State);
                    Assert.Equal(Receipt.ReplayContextFingerprint,
                        ConductorParallelAcceptanceAttemptCoordinator.BuildReplayContextFingerprint(Goal));
                    return new(PassedReceiptReplayPredicate.OutstandingFullGateObligation,
                        $"Pending Acceptance gate evidence bound to {Branch}",
                        $"id={item.Id} owner=Acceptance state=Failed scope={CriterionEvidenceScopes.FullAcceptanceGate} candidate={Branch}");
                default:
                    throw new ArgumentException($"Unknown proof change '{change}'.", nameof(change));
            }
        }

        private CriterionEvidenceObligation Bind(int index, string candidate) =>
            Kernel.MapCriterionEvidenceOwner(Goal.Id, index, 1, CriterionEvidenceOwner.Acceptance,
                Provenance, CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: candidate);

        private AcceptanceVerificationSummary RunVerifier(ConductorParallelAcceptanceCandidate candidate)
        {
            VerifierInvocations++;
            _clock = _clock.AddMilliseconds(VerifierElapsedMilliseconds);
            return PassingSummary(candidate);
        }

        private AcceptanceVerificationSummary PassingSummary(ConductorParallelAcceptanceCandidate candidate) =>
            new(true, [], BranchHeadSha: candidate.BranchHeadSha, MainHeadSha: candidate.MainHeadSha, TestResultPaths: _trxPaths);

        private static void WriteTrx(string path, bool passed) =>
            File.WriteAllText(path, $"""
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results><UnitTestResult testName="ReplayFixture.Check" outcome="{(passed ? "Passed" : "Failed")}" /></Results>
                  <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="{(passed ? 1 : 0)}" failed="{(passed ? 0 : 1)}" /></ResultSummary>
                </TestRun>
                """);

        private static string Hash(string text) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

        public void Dispose() => TryDeleteDirectory(_root);
    }
}
