using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.MergeTrainReceiptTransitions;
using static TrainMemberAdmissionModelTests;
using Admission = Mcg.AgentOrchestrator.App.Orchestration.TrainMemberAdmissionTransitions;

public sealed class TrainMemberAdmissionOrderingTests : AcceptanceCohortWorkflowTests
{
    [Fact]
    public void RefusedCarryReleasesPeersOnlyForGroupedWork()
    {
        var refused = Binding("pair", DecisionKind.Defer) with { HasRefusedCarryMember = true };
        Assert.True(Admission.Decide([refused], Ready, grouped: true).FreshAdmissionAllowed);
        Assert.Equal("pair", Admission.Decide([refused], Ready).First?.Train);

        var other = Binding("other", DecisionKind.Defer);
        Assert.Equal("other", Admission.Decide([refused, other], Ready, grouped: true).First?.Train);
    }

    [Fact]
    public void BindingReadFailureBlocksAdmissionOncePerTickAndRetriesNextTick()
    {
        var admission = new SoloRepairBypassSeniority();
        var lines = new List<string>();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var database = Path.Combine(directory.FullName, "receipts.db");
            var store = new MergeTrainAcceptanceStore(database);
            // Break the waiting-receipt query after the store has initialized its schema.
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "ALTER TABLE merge_train_receipts RENAME TO unavailable_receipts";
                command.ExecuteNonQuery();
            }
            admission.BeginTick([], 1, lines);
            Assert.False(admission.TryReadBindings(store, 1, lines.Add));
            Assert.False(admission.TryReadBindings(store, 1, lines.Add, new Dictionary<string, ParallelLandingOutcome>()));
            Assert.False(admission.TryReadBindings(store, 1, lines.Add));
            Assert.StartsWith("TRAIN_RECEIPT_READ_FAILED tick=1 error=", Assert.Single(lines), StringComparison.Ordinal);

            admission.BeginTick([], 2, lines);
            Assert.False(admission.TryReadBindings(store, 2, lines.Add));
            Assert.StartsWith("TRAIN_RECEIPT_READ_FAILED tick=2 error=", lines[1], StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Replay54d11b73_TrainLandsBeforeSoloReplay(bool train)
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        try
        {
            AddAcceptanceManifest(repo);
            var kernel = new AgentOrchestratorKernel();
            string[] paths = [
                "tests/Mcg.AgentOrchestrator.Core.Tests/First.cs",
                "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Second.cs",
                "tests/Mcg.AgentOrchestrator.Dashboard.Tests/Third.cs"
            ];
            var goals = paths.Select(path =>
            {
                var label = Path.GetFileNameWithoutExtension(path);
                var goal = CreateCompletedGoal(kernel, label, repo);
                var sha = CreateWorktreeCandidate(repo, goal.Id, path, label);
                const string criterion = "The full acceptance gate passes";
                kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                    [criterion], VerificationClass.TestVerifiable, [], []) { AcceptanceGateOwnedAcceptanceCriteria = [criterion] });
                var obligation = kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance,
                    "test", CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: sha);
                kernel.RecordCriterionEvidence(goal.Id, obligation.Id, obligation.Owner, sha,
                    $"full-acceptance:{sha}", obligation.RequiredScope, true, "Passed for this candidate");
                return goal;
            }).ToArray();
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var verifier = new SequenceAcceptanceVerifier(
                [new AcceptanceVerificationResult(true, false, 0, null,
                    Checks: [new AcceptanceCheckResult("passed train", true, 0, null)],
                    TestResultPaths: [WritePassingTrx(repo, "passed-train.trx")])]);
            var driver = new ConductorDriver(kernel, workspace, verifier,
                AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
                runAcceptanceAttemptsInCurrentProcess: true, cleanupHooks: CreateIsolatedCleanupContext(repo).Hooks);
            var policy = ConductorAutonomyPolicy.Permissive with { AcceptanceWidth = 3 };
            var goal = goals[0];
            var coordinator = driver.ParallelAcceptanceAttemptCoordinator;
            var solo = driver.ReadAcceptanceCandidate(goal);
            var seed = coordinator.Evaluate(solo, policy,
                (candidate, _, _, _, _) => ConductorParallelAcceptanceRunResult.Accepted(candidate,
                    new AcceptanceVerificationSummary(true, [], TestResultPaths: [WritePassingTrx(repo, "solo.trx")],
                        BranchHeadSha: candidate.BranchHeadSha, MainHeadSha: candidate.MainHeadSha)));
            Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, seed.Kind);
            // Inline evaluation bypasses the verifier that journals the passing revision pair for landing.
            GoalOperationJournal.AcceptancePassed(repo, goal, "conductor:acceptance",
                solo.BranchHeadSha, solo.MainHeadSha, "Passed solo acceptance");
            coordinator.MarkReconciled(seed.Attempt);
            Assert.True(coordinator.HasPassedReconciledReceipt(goal.Id.Value));
            var store = new MergeTrainAcceptanceStore(Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db"));
            if (train)
            {
                new BackgroundGateStartHarness().Inline(driver);
                var selection = ProjectTrainSelection(driver, goals);
                var started = driver.RunMergeTrain(selection, goals, policy, runGateInBackground: true);
                Assert.Contains("outcome=inflight", started.Detail, StringComparison.Ordinal);
            }
            var receipt = train ? Assert.Single(store.ReadPassedReceiptsForGoal(goal.Id)) : null;
            var pending = new BackgroundGateStartHarness();
            pending.Capture(driver);
            AdmissionFactsTestData.Warm(driver, kernel);
            BatchTickSummary? observed = null;
            _ = new ConductorBatchLoop().Run(kernel, driver, policy,
                Path.Combine(repo, "no-stop"), maxIterations: 1, onTick: summary => observed = summary);
            var lines = Assert.IsType<BatchTickSummary>(observed).ProgressLines?.ToList() ?? [];
            if (receipt is null)
            {
                Assert.Contains(lines, line => line.Contains($"result=replayed goal={goal.Id.Value[..8]}", StringComparison.Ordinal));
                Assert.NotNull(coordinator.TryReadLatest(goal.Id.Value)?.ReplayLandedAt);
                // Solo replay lands in this tick. Recording and cleanup advance the goal later.
                Assert.Equal("First", RunGitOutput(repo, "show", $"{TrunkBranchName.Default}:{paths[0]}").Trim());
                Assert.Equal(0, verifier.RunCount);
                return;
            }
            var deferred = lines.FindIndex(line => line.Contains(
                $"result=deferred reason=TrainMemberReceiptFirst goal={goal.Id.Value[..8]} train={receipt.Identity.Value}", StringComparison.Ordinal));
            var landed = lines.FindIndex(line => line.Contains(
                $"outcome=passed attempts=1 landings=3 receipt={receipt.ReceiptId}", StringComparison.Ordinal));
            Assert.True(deferred >= 0 && landed > deferred, string.Join(Environment.NewLine, lines));
            Assert.DoesNotContain(lines, line => line.Contains($"result=replayed goal={goal.Id.Value[..8]}", StringComparison.Ordinal) ||
                line.Contains("reason=MemberDecidedThisTick", StringComparison.Ordinal));
            Assert.All(goals, member => Assert.Equal(GoalStatus.Completed, kernel.GetGoal(member.Id).Status));
            Assert.Empty(store.ReadWaitingPassedReceipts());
            Assert.Equal(1, verifier.RunCount);
            Assert.Equal(0, pending.StartCount);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Fact]
    public void OverlapHonorsKeptReceiptUntilLoserRetiresByName()
    {
        var winner = Binding("winner", DecisionKind.LandNow);
        var loser = Binding("other", DecisionKind.Defer, $"EarlierSelectionKept kept={winner.ReceiptId}") with
        {
            CompletedAt = winner.CompletedAt.AddMinutes(-1)
        };
        var decision = Admission.Decide([loser, winner], Ready);
        Assert.Equal(winner.ReceiptId, decision.First!.ReceiptId);
        Assert.Equal(decision.First, Admission.Decide([winner, loser], Ready).First);
        Assert.False(Admission.Decide([loser], Ready).FreshAdmissionAllowed);
        var retired = Binding("other", DecisionKind.Retire, "StaleMain");
        var released = Admission.Decide([retired], Ready);
        Assert.Equal(loser.Train, Assert.Single(released.RetiredTrains));
        Assert.True(released.FreshAdmissionAllowed);
    }

    [Fact]
    public void ConflictingApprovalsRequireRetirementBeforeReacquisition()
    {
        var current = Binding("current", DecisionKind.LandNow);
        var stale = Binding("previous", DecisionKind.LandNow) with { CandidateRevision = "previous" };
        Assert.Equal(current.Train, Admission.Decide([stale, current], Ready).First!.Train);
        var pending = Admission.Decide([stale], Ready);
        Assert.Equal(Admission.State.BindingObsolete, pending.State);
        Assert.False(pending.FreshAdmissionAllowed);
        var retired = Binding(stale.Train, DecisionKind.Retire, "StaleMember");
        Assert.False(Admission.Decide([retired, current], Ready).FreshAdmissionAllowed);
        Assert.True(Admission.Decide([retired], Ready).FreshAdmissionAllowed);
    }

    [Fact]
    public void RepairableHoldBlocksFreshAdmissionUntilExpiry()
    {
        var held = Binding("held", DecisionKind.Defer, "MemberNotReady");
        var generation = new Generation(held.ReceiptId, held.CompletedAt);
        var state = Apply(new(Stage.Passed, generation, Wait: held.Wait), new MemberHoldStarted(), held.CompletedAt).State;
        var deadline = held.CompletedAt + MemberWaitBudget;
        var before = Apply(state, new WaitTick(Guid.NewGuid(), true), deadline.AddTicks(-1)).State;
        Assert.Equal(Stage.Passed, before.Stage);
        var blocked = Admission.Decide([held with { Wait = before.Wait }], Ready);
        Assert.Equal(Admission.State.ReceiptHeldRepairable, blocked.State);
        Assert.False(blocked.FreshAdmissionAllowed);
        var expired = Apply(before, new WaitTick(Guid.NewGuid(), true), deadline);
        Assert.Equal(Stage.Invalidated, expired.State.Stage);
        Assert.True(Admission.Decide([], Ready).FreshAdmissionAllowed);
    }
}
