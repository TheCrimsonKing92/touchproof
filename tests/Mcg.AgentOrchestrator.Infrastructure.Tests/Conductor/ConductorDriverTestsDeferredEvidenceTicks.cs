using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

[Xunit.Collection("IsolatedProcessSpawningShardD")]
public sealed class ConductorDriverTestsDeferredEvidenceTicks
{
    [Fact]
    public void RestoredLegacyReviewerGoalSchedulesBackgroundAcceptance()
    {
        var (kernel, goal) = ReviewGoalWithoutTester();
        PassVerification(kernel, goal, goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer));
        var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
        var at = DateTimeOffset.UnixEpoch;
        var root = ConductorDriverFixture.CreateTempDirectory();
        try
        {
            var dispatch = new TaskDispatchRecord("codex-cli", "review", root, at,
                WorkerProviderKind: ProviderKind.OpenAICodexCli);
            kernel.RecordTaskDispatch(goal.Id, reviewer.Id, dispatch);
            const string output = """
                WORKER_RESULT:
                files: none
                commands: inspected candidate
                tests: deferred - AcceptanceTests
                commit: none
                blockers: none
                model_fit: fixture
                skills: none
                confidence: high
                findings: [{"stable_id":"old","state":"open","severity":"advisory","category":"code-quality","location":{"file":"src/Target.cs","region":"Run"},"description":"Clarify the guard."}]
                touched_anchors: []
                criteria_verdicts: []
                verdict: pass
                END_WORKER_RESULT
                """;
            kernel.RecordDispatchExecutionResult(goal.Id, reviewer.Id,
                new TaskVerificationRecord(dispatch.Command, root, 0, output, "", at.AddSeconds(1),
                    WorkerResultPresent: true, DispatchStartedAt: at, DispatchAttemptAt: at));

            var restoredKernel = AgentOrchestratorKernel.FromSnapshot(kernel.ExportSnapshot());
            var restoredGoal = Assert.Single(restoredKernel.Goals);
            Assert.Equal(GoalStatus.Verified, restoredGoal.Status);
            Assert.True(AcceptancePrecheck.HasCompletedPassedVerificationForAllTasks(restoredGoal));

            const string candidateSha = "1111111111111111111111111111111111111111";
            const string mainSha = "2222222222222222222222222222222222222222";
            var launches = 0;
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(root, "acceptance-attempts"), TrunkBranchName.Default,
                isProcessAlive: _ => true, launchOwnedProcess: _ =>
                {
                    launches++;
                    return new ConductorParallelAcceptanceOwnedProcessLaunchResult(4242);
                });
            var driver = new ConductorDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getRunningPaidWorkerCount: () => 0,
                createWorkspace: _ => throw new InvalidOperationException("The candidate already has a workspace."),
                dispatchAndStart: _ => throw new InvalidOperationException("All worker tasks are complete."),
                startRecordedDispatches: null,
                buildServerShutdown: null,
                runAcceptanceVerification: _ => throw new InvalidOperationException("Expected background acceptance."),
                runAdvisorySemanticAcceptance: null,
                retryTask: null,
                recordTaskNote: null,
                recordCriterionRetryFeedback: null,
                clearCriterionRetryFeedback: null,
                rebaseOntoMain: _ => new(GoalWorktreeRebaseStatus.AlreadyFastForwardable, "goal/test", "OK", [], null),
                land: (_, _) => throw new InvalidOperationException("Acceptance has not run yet."),
                afterSuccessfulLanding: null,
                record: _ => { },
                cleanup: _ => throw new InvalidOperationException("Acceptance has not run yet."),
                writeEscalation: (_, _, _) => { },
                classifyChangeRisk: _ => null,
                runAcceptanceVerificationWithSlot: (_, _) => throw new InvalidOperationException("Expected background acceptance."),
                parallelAcceptanceAttemptCoordinator: coordinator,
                getAcceptanceSlotCount: _ => 1,
                resolveAcceptanceHeads: _ => (candidateSha, mainSha),
                getLandingFileScopes: _ => ["src/Target.cs"]);

            Assert.Empty(coordinator.GetUnreconciledAttempts([restoredGoal.Id.Value]));
            driver.BeginTick();
            var result = driver.AdvanceOnce(restoredGoal, ConductorAutonomyPolicy.Conservative);
            Assert.Equal(GoalLifecycleState.Verifying, Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome).State);
            Assert.Equal(1, launches);
            var attempt = Assert.Single(coordinator.GetUnreconciledAttempts([restoredGoal.Id.Value]));
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, attempt.Outcome);
            Assert.Equal(restoredGoal.Id.Value, attempt.GoalId);
            Assert.Equal(candidateSha, attempt.BranchHeadSha);
            Assert.Equal(mainSha, attempt.MainHeadSha);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData(false, false)]
    [Xunit.InlineData(true, false)]
    [Xunit.InlineData(false, true)]
    [Xunit.InlineData(true, true)]
    public void ContractValidDeferredReviewNeverRedispatchesAcrossUnchangedTicks(bool restart, bool waive)
    {
        var (kernel, goal) = SimpleGoal("Keep deferred evidence at its owner");
        var candidateSha = new string('a', 40);
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
            ["Full acceptance passed", "Operator observed the native behavior"], VerificationClass.TestVerifiable, [], []));
        kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance,
            "operator", findingStableId: "missing-full-gate", expectedCandidateSha: candidateSha);
        kernel.MapCriterionEvidenceOwner(goal.Id, 1, 1, CriterionEvidenceOwner.Operator,
            "operator", "operator:native", expectedCandidateSha: candidateSha);
        PassVerification(kernel, goal, goal.Tasks.Single(), hasCommittedChanges: true);
        var reviewer = kernel.AddTask(goal.Id, AgentRole.Reviewer, "Review source and defer external evidence", DefaultAgents());
        kernel.RecordTaskDispatch(goal.Id, reviewer.Id, new TaskDispatchRecord(
            "fixture", "review", "C:\\fixture", DateTimeOffset.UtcNow, BaseCommit: candidateSha));
        const string output = """
            WORKER_RESULT:
            files: none
            commands: inspect source
            tests: not-run - modeled read-only reviewer
            commit: none
            blockers: Full acceptance evidence is pending at its owner.
            findings: [{"stable_id":"missing-full-gate","state":"open","location":{"file":"config/acceptance-manifest.json","region":"full-gate"},"description":"The acceptance executor has not produced its receipt.","severity":"blocking","category":"acceptance-owned"}]
            touched_anchors: []
            criteria_verdicts: [{"criterion_index":0,"verdict":"not-verifiable","evidence":"Acceptance executor owns this receipt"},{"criterion_index":1,"verdict":"not-verifiable","evidence":"Operator owns native observation"}]
            verdict: needs-work
            model_fit: fixture/model - deterministic contract control
            skills: none
            confidence: high
            END_WORKER_RESULT
            """;
        kernel.RecordDispatchExecutionResult(goal.Id, reviewer.Id, new TaskVerificationRecord(
            "review", "C:\\fixture", 0, output, "", DateTimeOffset.UtcNow, WorkerResultPresent: true));
        Assert.Equal(WorkTaskStatus.Completed, reviewer.Status);
        kernel.RecordPreReviewEvidence(goal.Id, reviewer.Id, new PreReviewEvidenceReceipt(
            goal.Id.Value,
            ReviewerRound: 1,
            CandidateSha: candidateSha,
            SelectedFocusedTests: ["Infrastructure.Tests: ConductorDriverTests"],
            Disposition: PreReviewEvidenceDisposition.Green,
            PassedCheckCount: 1,
            FailedCheckCount: 0,
            Checks: [new PreReviewEvidenceCheckReceipt(
                "ConductorDriverTests", "Infrastructure.Tests: ConductorDriverTests", Passed: true, ExitCode: 0)],
            FailingTestIdentities: [],
            MappingReason: "Focused evidence coexists with pending external obligations",
            EvidencePointer: "fixture://focused-green",
            RecordedAt: DateTimeOffset.UtcNow));

        var starts = 0;
        var retries = 0;
        var landings = 0;
        var acceptanceRuns = 0;
        var driver = MakeDriver(
            getFacts: _ => GoalLifecycleFacts.None,
            runAcceptanceSummary: _ =>
            {
                acceptanceRuns++;
                return new AcceptanceVerificationSummary(true, [], BranchHeadSha: candidateSha);
            },
            resolveAcceptanceHeads: _ => (candidateSha, new string('b', 40)),
            dispatchAndStart: _ => { starts++; return DispatchStartOutcome.Started(); },
            retryTaskWithRoundKind: (goalId, taskId, message, kind) =>
            {
                retries++;
                return kernel.RetryTask(goalId, taskId, message, retryRoundKind: kind);
            },
            land: item =>
            {
                landings++;
                return new LandingResult(item.Id.Value, item.Id.Value[..8], new LandingDecision.Promote(), "integration", true, "landed");
            });
        string? identity = null;
        for (var tick = 0; tick < 10; tick++)
        {
            if (restart && tick == 5)
            {
                kernel = AgentOrchestratorKernel.FromSnapshot(JsonSerializer.Deserialize<OrchestratorSnapshot>(
                    JsonSerializer.Serialize(kernel.ExportSnapshot()))!);
                goal = kernel.GetGoal(goal.Id);
            }
            var persistedReviewer = goal.Tasks.Single(task => task.Id == reviewer.Id);
            var focusedReceipt = Assert.Single(persistedReviewer.PreReviewEvidenceHistory);
            Assert.Equal(candidateSha, focusedReceipt.CandidateSha);
            Assert.Equal("fixture://focused-green", focusedReceipt.EvidencePointer);
            Assert.Equal(PreReviewEvidenceDisposition.Green, focusedReceipt.Disposition);
            driver.BeginTick(kernel, tick + 1);
            var result = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);
            var held = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
            Assert.True(held.StableIdentity?.StartsWith("criterion-evidence:", StringComparison.Ordinal) == true,
                JsonSerializer.Serialize(new { tick, held, goal.Status, tasks = goal.Tasks.Select(task => new { task.RequiredRole, task.Status }) }));
            identity ??= held.StableIdentity;
            Assert.Equal(identity, held.StableIdentity);
        }
        Assert.Equal(0, starts);
        Assert.Equal(0, retries);
        Assert.Equal(0, landings);
        Assert.True(acceptanceRuns > 0);
        Assert.Equal(CriterionEvidenceOwner.Operator, Assert.Single(goal.GetOutstandingCriterionEvidenceObligations(candidateSha)).Owner);

        if (waive)
        {
            var acceptanceObligation = Assert.Single(goal.CriterionEvidenceObligations,
                item => item.Owner == CriterionEvidenceOwner.Acceptance);
            Assert.True(acceptanceObligation.HasSatisfiedEvidenceFor(candidateSha));
            var operatorObligation = Assert.Single(goal.GetOutstandingCriterionEvidenceObligations(candidateSha));
            var waiver = kernel.WaiveAcceptanceCriterion(goal.Id, operatorObligation.Criterion,
                "Operator observation is no longer required.", "operator@example",
                currentCandidateSha: candidateSha);
            Assert.Null(waiver.Dispositions);
            if (restart)
            {
                kernel = AgentOrchestratorKernel.FromSnapshot(JsonSerializer.Deserialize<OrchestratorSnapshot>(
                    JsonSerializer.Serialize(kernel.ExportSnapshot()))!);
                goal = kernel.GetGoal(goal.Id);
            }
            Assert.Empty(goal.GetOutstandingCriterionEvidenceObligations(candidateSha));
            Assert.Null(AcceptanceCriterionEvidence.RecordAndDescribeOutstanding(goal, candidateSha, kernel, "main"));
            driver.BeginTick(kernel, 11);
            var released = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

            Assert.IsType<ConductorAdvanceOutcome.Executed>(released.Outcome);
            Assert.Equal(1, landings);
            Assert.Equal(0, starts);
            Assert.Equal(0, retries);
            Assert.Equal(operatorObligation, Assert.Single(goal.CriterionEvidenceObligations,
                item => item.Owner == CriterionEvidenceOwner.Operator));
            Assert.Equal(CriterionEvidenceState.Pending, operatorObligation.State);
            Assert.Null(operatorObligation.ReceiptId);
            return;
        }

        candidateSha = new string('c', 40);
        driver.BeginTick(kernel, 11);
        var changed = Assert.IsType<ConductorAdvanceOutcome.Held>(driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive).Outcome);
        Assert.NotEqual(identity, changed.StableIdentity);
    }
}
