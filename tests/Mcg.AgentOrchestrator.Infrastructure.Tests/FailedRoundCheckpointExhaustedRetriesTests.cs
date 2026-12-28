using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static FailedRoundCheckpointFixture;

public sealed class FailedRoundCheckpointExhaustedRetriesTests
{
    [Fact]
    public void DeveloperReroute_ExhaustedRetriesDirtyRound_CheckpointsIntegratesAndDispatches() =>
        AssertRecovery(AgentRole.Developer);

    [Fact]
    public void DeveloperReroute_ExitZeroThenDelayedFailedVerification_CheckpointsAndDispatches() =>
        AssertRecovery(AgentRole.Developer, separateExitRefresh: true);

    [Fact]
    public void PlannerReplan_ExhaustedRetriesDirtyRound_CheckpointsIntegratesAndDispatches() =>
        AssertRecovery(AgentRole.Planner);

    [Fact]
    public void DeveloperReroute_ExhaustedRetriesUncoveredEdits_RefusesWithCauseAndLeavesFiles()
    {
        using var f = new FailedRoundCheckpointFixture();
        var noteStart = ExhaustRetries(f, dirty: false);
        AssertDecline(f, "worktree-clean", noteStart);
        File.WriteAllText(Path.Combine(f.Worktree, "seed.txt"), "outside the round");
        File.WriteAllText(Path.Combine(f.Worktree, "extra.txt"), "uncovered");
        var head = Git(f.Worktree, "rev-parse", "HEAD");
        var status = Git(f.Worktree, "status", "--porcelain=v1");
        f.Retry();
        string? reason = null;
        var driver = f.Driver(_ => Assert.Fail("Uncovered edits reached dispatch."), message => reason = message);

        var advance = driver.AdvanceOnce(f.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.IsType<ConductorAdvanceOutcome.Escalated>(advance.Outcome);
        Assert.EndsWith("Failed-round checkpoint declined: no-receipt.", reason);
        Assert.Equal(head, Git(f.Worktree, "rev-parse", "HEAD"));
        Assert.Equal(status, Git(f.Worktree, "status", "--porcelain=v1"));
        Assert.Equal("outside the round", File.ReadAllText(Path.Combine(f.Worktree, "seed.txt")));
        Assert.Equal("uncovered", File.ReadAllText(Path.Combine(f.Worktree, "extra.txt")));
    }

    [Fact]
    public void DeveloperReroute_MissingLowIntegritySetup_LeavesDirtyWithoutReceipt()
    {
        using var f = new FailedRoundCheckpointFixture();
        var noteStart = ExhaustRetries(f, dirty: true, missingSetup: true);
        AssertDecline(f, "low-integrity-refused", noteStart);
        Assert.Equal("last retry", File.ReadAllText(Path.Combine(f.Worktree, "seed.txt")));
    }

    [Theory]
    [InlineData("committed")]
    [InlineData("checkpointed")]
    [InlineData("cancelled")]
    [InlineData("worktree-unavailable")]
    [InlineData("worktree-not-inspected")]
    public void FailedDeveloperVerification_RecordsSingleDecline(string reason)
    {
        using var f = new FailedRoundCheckpointFixture();
        var end = f.DispatchedAt.AddMinutes(1);
        var process = f.Process with { CompletedAt = end, ExitCode = 1, WasCancelled = reason == "cancelled" };
        var verification = new TaskVerificationRecord("worker command", f.Worktree, 1, "", "failed", end);
        var evidence = GoalWorktreeDispatchEvidence.Unknown with { DirtyPaths = ["seed.txt"] };
        var decline = reason switch
        {
            "worktree-unavailable" => "worktree-unavailable",
            "worktree-not-inspected" => null,
            _ => CompletedProcessOutcomeBuilder.FailedRoundReceiptDeclineReason(evidence,
                committed: reason == "committed", checkpointed: reason == "checkpointed",
                lowIntegrityRefused: false, wasCancelled: process.WasCancelled)
        };
        BackgroundDispatchRunner.ApplyRefreshOutcome(f.Kernel, f.Goal.Id, f.Worker.Id,
            new DispatchRefreshOutcome(process, verification) { FailedRoundReceiptDecline = decline });

        AssertDecline(f, reason);
    }

    private static void AssertDecline(FailedRoundCheckpointFixture f, string reason, int noteStart = 0)
    {
        Assert.Null(f.Worker.LastDispatch!.FailedRoundCheckpointReceipt);
        var note = Assert.Single(f.Goal.Timeline.Skip(noteStart), entry => entry.TaskId == f.Worker.Id &&
            entry.Kind == ProgressKind.TaskNote && entry.Message.StartsWith("FailedRoundReceiptDeclined:", StringComparison.Ordinal));
        Assert.Equal($"FailedRoundReceiptDeclined: reason={reason}", note.Message);
    }

    private static void AssertRecovery(AgentRole role, bool separateExitRefresh = false)
    {
        using var f = new FailedRoundCheckpointFixture();
        var noteStart = ExhaustRetries(f, dirty: true, separateExitRefresh: separateExitRefresh);
        Assert.False(f.Worker.LastVerification!.HasCommittedChanges);
        Assert.Equal(f.Worker.LastDispatch!.WorktreeHeadSha, Git(f.Worktree, "rev-parse", "HEAD"));
        var receipt = Assert.IsType<FailedRoundCheckpointReceipt>(f.Worker.LastDispatch!.FailedRoundCheckpointReceipt);
        Assert.Equal(f.DispatchId, receipt.DispatchId);
        Assert.Equal(new[] { "extra.txt", "seed.txt" }, receipt.DirtyPaths.Order().ToArray());
        Assert.DoesNotContain(f.Goal.Timeline.Skip(noteStart), entry => entry.Message.StartsWith("FailedRoundReceiptDeclined:", StringComparison.Ordinal));
        f.Retry();
        if (role == AgentRole.Planner)
        {
            var planner = f.Kernel.AddTask(f.Goal.Id, role, "Revise plan", AgentCatalog.Default().Agents,
                beforeRole: AgentRole.Developer);
            f.Kernel.ReportTaskProgress(f.Goal.Id, f.Worker.Id, WorkTaskStatus.Cancelled, "Replanning.");
            Assert.Equal(WorkTaskStatus.Assigned, planner.Status);
        }

        File.WriteAllText(Path.Combine(f.Repository, "main.txt"), "advanced");
        Git(f.Repository, "add", "main.txt");
        Git(f.Repository, "commit", "-m", "Advance main");
        var starts = 0;
        void Start()
        {
            starts++;
            Assert.Empty(Git(f.Worktree, "status", "--short"));
            Assert.Equal("advanced", File.ReadAllText(Path.Combine(f.Worktree, "main.txt")));
            Assert.Equal("last retry", File.ReadAllText(Path.Combine(f.Worktree, "seed.txt")));
        }
        var driver = role == AgentRole.Developer
            ? f.Driver(_ => Start(), reason => Assert.Fail(reason))
            : CreateDriver(f, Start, reason => Assert.Fail(reason));
        var advance = driver.AdvanceOnce(f.Goal, ConductorAutonomyPolicy.Permissive);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(advance.Outcome);
        Assert.Equal(1, starts);
        var history = f.Worker.DispatchHistory[^1];
        Assert.Null(history.FailedRoundCheckpointReceipt);
        var decision = Assert.IsType<FailedRoundCheckpointDecision>(history.FailedRoundCheckpointDecision);
        Assert.Equal(FailedRoundCheckpointOutcome.Committed, decision.Outcome);
        Assert.Equal(receipt.DispatchId, decision.DispatchId);
        var sha = Git(f.Worktree, "log", "--format=%H", $"--grep=^Dispatch: {receipt.DispatchId}$");
        Assert.Equal(40, sha.Length);
        Assert.Equal(sha, decision.CommitSha);
        Git(f.Worktree, "merge-base", "--is-ancestor", sha, GoalWorktrees.BranchName(f.Goal.Id));
        Assert.Equal("last retry", Git(f.Worktree, "show", sha + ":seed.txt"));
        Assert.Equal("new file", Git(f.Worktree, "show", sha + ":extra.txt"));
    }

    private static int ExhaustRetries(FailedRoundCheckpointFixture f, bool dirty, bool missingSetup = false,
        bool separateExitRefresh = false)
    {
        const string output = IncompleteScopeRetryRecovery.ResultBlock;
        const string failedBuild = """
            WORKER_RESULT:
            files: seed.txt, extra.txt
            commands: Invoke-WorkerBuildCheck.ps1
            tests: fail - Invoke-WorkerBuildCheck.ps1 compiler exit 1
            commit: none
            blockers: exact-blocker - Managed build b11ae61e37684d08a1a93624aa41e559 returned compiler exit 1 without file, line or diagnostic code
            model_fit: OpenAI/gpt-6.2-sol - adequate - checkpoint recovery
            skills: dotnet-windows-build-hygiene
            confidence: medium
            assigned_scope_complete: false
            END_WORKER_RESULT
            """;
        f.Complete(1, output, "");
        var policy = ConductorAutonomyPolicy.Permissive with { MaxCriterionRetries = 2 };
        var driver = f.Driver(_ => { }, reason => Assert.Fail(reason));
        var noteStart = 0;
        for (var retry = 1; retry <= policy.MaxCriterionRetries; retry++)
        {
            f.Kernel.RecordCriterionRetryFeedback(f.Goal.Id, f.Worker.Id, [$"Correct scope attempt {retry}"]);
            f.Kernel.RetryTaskAutomatically(f.Goal.Id, f.Worker.Id, $"Retry {retry}", RetryCause.ContractClarification);
            var advance = driver.AdvanceOnce(f.Goal, policy);
            Assert.IsType<ConductorAdvanceOutcome.Executed>(advance.Outcome);
            var failedCompilation = retry == policy.MaxCriterionRetries;
            noteStart = f.Goal.Timeline.Count;
            f.CompleteRetry(failedCompilation ? failedBuild : output, failedCompilation ? 0 : 1, () =>
            {
                if (retry == 1 || dirty)
                    File.WriteAllText(Path.Combine(f.Worktree, "seed.txt"), retry == 1 ? "first retry" : "last retry");
                if (retry == 2 && dirty)
                    File.WriteAllText(Path.Combine(f.Worktree, "extra.txt"), "new file");
            }, failedCompilation, missingSetup, failedCompilation && separateExitRefresh);
        }
        Assert.Equal(WorkTaskStatus.Failed, f.Worker.Status);
        var verification = f.Worker.LastVerification!;
        Assert.Equal(0, verification.ObservedRootExitCode);
        Assert.Equal(0, verification.ChildExitCode);
        Assert.Equal(1, verification.ExitCode);
        Assert.False(verification.AssignedScopeComplete);
        Assert.Contains("WORKER_RESULT reported failed worker build check", verification.StandardError);
        Assert.Contains("receipt-hit", verification.FullStandardError ?? verification.StandardError);
        Assert.True(f.Worker.LastDispatch!.SandboxLowIntegrity);
        var outcome = DispatchFailureClassifier.Classify(f.Worker, verification);
        Assert.Contains("rule=incomplete-scope-declaration", outcome.ClassifierReceipt);
        var facts = driver.BuildFailedGoalRecoveryFacts(f.Goal, policy, GoalLifecycleState.Failed);
        Assert.Equal(2, facts.AutomaticAcceptanceRetryCount);
        var decision = FailedGoalRecoveryPolicy.Evaluate(facts);
        Assert.Equal("real-failure-budget-exhausted", decision.DiscriminatingEvidence);
        return noteStart;
    }

    private static ConductorDriver CreateDriver(FailedRoundCheckpointFixture f, Action onDispatch, Action<string> onEscalation) =>
        new(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true), getRunningPaidWorkerCount: () => 0,
            createWorkspace: _ => "unused",
            dispatchAndStart: _ => { onDispatch(); return DispatchStartOutcome.Started(); },
            startRecordedDispatches: null, buildServerShutdown: null,
            runAcceptanceVerification: _ => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
            runAdvisorySemanticAcceptance: null, retryTask: null, recordTaskNote: null,
            recordCriterionRetryFeedback: null, clearCriterionRetryFeedback: null,
            rebaseOntoMain: _ => new GoalWorktreeRebaseResult(GoalWorktreeRebaseStatus.AlreadyFastForwardable,
                GoalWorktrees.BranchName(f.Goal.Id), "current", [], null),
            land: (goal, _) => new LandingResult(goal.Id.Value, goal.Id.Value[..8], new LandingDecision.Promote(),
                LandingExecutor.IntegrationBranchName, MainAdvanced: true, "landed"),
            afterSuccessfulLanding: null, record: _ => { },
            cleanup: _ => new GoalWorktreeRemoveResult("clean", null, [], null),
            writeEscalation: (_, _, reason) => onEscalation(reason), classifyChangeRisk: _ => null,
            integrateMainBeforeDeveloperDispatch: _ => throw new InvalidOperationException("Unexpected Developer dispatch."),
            integrateMainBeforeReadOnlyDispatch: new FailedRoundCheckpointPreDispatch(
                f.Kernel, f.Repository, TrunkBranchName.Default).IntegrateMainBeforeReadOnlyDispatch);
}
