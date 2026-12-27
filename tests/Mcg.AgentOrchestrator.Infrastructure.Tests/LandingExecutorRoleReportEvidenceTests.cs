using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel safe: real git repositories are fixture-owned; the class fixture retains build-root isolation.
public sealed class LandingExecutorRoleReportEvidenceTests : Xunit.IClassFixture<IsolatedDotnetRootFixture>
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Execute_ReviewerExecutedDeveloperReport_RequiresPassingReview(bool reviewed)
    {
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            var (workspace, kernel, goal, wait, candidate) = CreateCandidate(repo,
                criterion: RoleReportEvidenceClosureTestsReviewerExecutor.ReportCriterion);
            var mainBefore = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
            TaskSpec? reviewer = null;
            if (reviewed)
            {
                reviewer = kernel.AddTask(goal.Id, AgentRole.Reviewer, "Inspect Developer report",
                    AgentCatalog.Default().Agents);
                var started = DateTimeOffset.UtcNow;
                kernel.RecordTaskDispatch(goal.Id, reviewer.Id, new TaskDispatchRecord(
                    "codex-cli", "inspect", repo, started, BaseCommit: candidate));
                // Prepare the round directly so the earlier per-criterion closure cannot consume this wait.
                reviewer.RecordVerification(new TaskVerificationRecord(
                    "inspect", repo, 0, RoleReportEvidenceClosureTests.RoleOutput("pass", "met"), string.Empty,
                    started.AddSeconds(1), WorkerResultPresent: true, ReviewedCommit: candidate,
                    DispatchStartedAt: started));
                Assert.Equal(VerificationTerminalContractStatus.Valid,
                    WorkerResultBlockers.AssessSubscriptionVerification(reviewer, reviewer.LastVerification!).Status);
                kernel.ReportWorkerTaskProgress(goal.Id, reviewer.Id, WorkTaskStatus.Completed, "Pass round recorded.");
                Assert.Equal(candidate, reviewer.LastVerification!.ReviewedCommit);
            }
            ProspectiveEvidenceGateFixture.WriteAttempt(workspace.OrchestratorDirectory,
                goal, candidate, ProspectiveEvidenceGateFixture.PassingRows);
            Assert.Equal(GoalStatus.Verified, goal.Status);
            Assert.False(wait.IsCompleted);
            Assert.Same(wait, Assert.Single(kernel.GetPendingHumanInput(goal.Id)));

            var result = LandingExecutor.Execute(kernel, goal, workspace);

            if (reviewed)
            {
                Assert.True(result.MainAdvanced, result.Message);
                Assert.IsNotType<LandingDecision.Escalate>(result.Decision);
                var mainAfter = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
                Assert.NotEqual(mainBefore, mainAfter);
                Assert.Equal(result.MergeCommitSha, mainAfter);
                Assert.Equal(0, GitCli.Run(repo, "merge-base", "--is-ancestor", candidate, "main").ExitCode);
                Assert.True(wait.IsCompleted);
                Assert.StartsWith($"ROLE_REPORT_EVIDENCE owner=developer task={reviewer!.Id.Value}", wait.Answer);
                Assert.Contains($"candidate={candidate} landing_candidate={candidate}", wait.Answer);
                Assert.EndsWith(" verdict=pass executor=reviewer", wait.Answer);
                Assert.Empty(kernel.GetPendingHumanInput(goal.Id));
            }
            else
            {
                Assert.False(result.MainAdvanced);
                var escalation = Assert.IsType<LandingDecision.Escalate>(result.Decision);
                Assert.Equal(2, escalation.Decision!.Rung);
                Assert.Contains(wait.Id.Value[..8], escalation.Reason, StringComparison.Ordinal);
                Assert.Equal(mainBefore, LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main"));
                Assert.False(wait.IsCompleted);
                Assert.Null(wait.Answer);
                Assert.Same(wait, Assert.Single(kernel.GetPendingHumanInput(goal.Id)));
                Assert.Equal($"ROLE_REPORT_EVIDENCE_SKIPPED request={wait.Id.Value[..8]} reason=owner-round-incomplete",
                    Assert.Single(goal.Timeline.Where(item => item.Message.StartsWith(
                        "ROLE_REPORT_EVIDENCE_SKIPPED", StringComparison.Ordinal))).Message);
            }
        }
        finally { LandingExecutorGitFixture.TryDeleteDirectory(repo); }
    }

    [Fact]
    public void Execute_WorkerOwnedDeveloperReport_LandsLikeIncident()
    {
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            var (workspace, kernel, goal, wait, candidate) = CreateCandidate(repo, owner: "worker");
            var mainBefore = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
            var (attemptId, _, _) = ProspectiveEvidenceGateFixture.WriteAttempt(workspace.OrchestratorDirectory,
                goal, candidate, ProspectiveEvidenceGateFixture.PassingRows);

            var result = LandingExecutor.Execute(kernel, goal, workspace);

            Assert.True(result.MainAdvanced);
            Assert.IsNotType<LandingDecision.Escalate>(result.Decision);
            var mainAfter = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
            Assert.NotEqual(mainBefore, mainAfter);
            Assert.Equal(result.MergeCommitSha, mainAfter);
            Assert.Equal(0, GitCli.Run(repo, "merge-base", "--is-ancestor", candidate, "main").ExitCode);
            Assert.True(wait.IsCompleted);
            Assert.StartsWith("ROLE_REPORT_EVIDENCE owner=developer", wait.Answer);
            Assert.Contains($"landing_candidate={candidate}", wait.Answer);
            Assert.Contains($"{ProspectiveEvidenceGateFixture.IncidentClass}@attempt {attemptId}", wait.Answer);
            Assert.EndsWith(" requested_owner=worker", wait.Answer);
            Assert.Empty(kernel.GetPendingHumanInput(goal.Id));
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(repo);
        }
    }

    [Fact]
    public void Execute_WorkerOwnedEmptyReport_EscalatesAndKeepsWait()
    {
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            var (workspace, kernel, goal, wait, candidate) = CreateCandidate(repo, owner: "worker", tests: "deferred - ");
            var mainBefore = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
            ProspectiveEvidenceGateFixture.WriteAttempt(workspace.OrchestratorDirectory,
                goal, candidate, ProspectiveEvidenceGateFixture.PassingRows);

            var result = LandingExecutor.Execute(kernel, goal, workspace);

            Assert.False(result.MainAdvanced);
            var escalation = Assert.IsType<LandingDecision.Escalate>(result.Decision);
            Assert.Equal(2, escalation.Decision!.Rung);
            Assert.Contains(wait.Id.Value[..8], escalation.Reason, StringComparison.Ordinal);
            Assert.Equal(mainBefore, LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main"));
            Assert.False(wait.IsCompleted);
            Assert.Null(wait.Answer);
            Assert.Same(wait, Assert.Single(kernel.GetPendingHumanInput(goal.Id)));
            var notes = goal.Timeline.Where(item => item.Message.StartsWith("ROLE_REPORT_EVIDENCE_SKIPPED", StringComparison.Ordinal));
            Assert.Equal($"ROLE_REPORT_EVIDENCE_SKIPPED request={wait.Id.Value[..8]} reason=developer-report-missing",
                Assert.Single(notes).Message);
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(repo);
        }
    }

    [Fact]
    public void Execute_PassedDeveloperReport_LandsAndClosesWait()
    {
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            var (workspace, kernel, goal, wait, candidate) = CreateCandidate(repo);
            var mainBefore = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
            var (attemptId, _, _) = ProspectiveEvidenceGateFixture.WriteAttempt(workspace.OrchestratorDirectory,
                goal, candidate, ProspectiveEvidenceGateFixture.PassingRows);

            var result = LandingExecutor.Execute(kernel, goal, workspace);

            Assert.True(result.MainAdvanced);
            Assert.IsNotType<LandingDecision.Escalate>(result.Decision);
            var mainAfter = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
            Assert.NotEqual(mainBefore, mainAfter);
            Assert.Equal(result.MergeCommitSha, mainAfter);
            Assert.Equal(0, GitCli.Run(repo, "merge-base", "--is-ancestor", candidate, "main").ExitCode);
            Assert.True(wait.IsCompleted);
            Assert.StartsWith("ROLE_REPORT_EVIDENCE owner=developer", wait.Answer);
            Assert.Contains($"landing_candidate={candidate}", wait.Answer);
            Assert.Contains($"{ProspectiveEvidenceGateFixture.IncidentClass}@attempt {attemptId}", wait.Answer);
            Assert.Empty(kernel.GetPendingHumanInput(goal.Id));
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(repo);
        }
    }

    [Fact]
    public void Execute_FailedDeveloperRound_EscalatesAndDeduplicatesSkip()
    {
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            var (workspace, kernel, goal, wait, candidate) = CreateCandidate(repo, failed: true);
            var mainBefore = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
            ProspectiveEvidenceGateFixture.WriteAttempt(workspace.OrchestratorDirectory,
                goal, candidate, ProspectiveEvidenceGateFixture.PassingRows);

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var result = LandingExecutor.Execute(kernel, goal, workspace);
                Assert.False(result.MainAdvanced);
                var escalation = Assert.IsType<LandingDecision.Escalate>(result.Decision);
                Assert.Equal(2, escalation.Decision!.Rung);
                Assert.Contains(wait.Id.Value[..8], escalation.Reason, StringComparison.Ordinal);
            }

            var notes = goal.Timeline.Where(item => item.Message.StartsWith("ROLE_REPORT_EVIDENCE_SKIPPED", StringComparison.Ordinal));
            Assert.Equal($"ROLE_REPORT_EVIDENCE_SKIPPED request={wait.Id.Value[..8]} reason=owner-round-incomplete",
                Assert.Single(notes).Message);
            Assert.Equal(mainBefore, LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main"));
            Assert.False(wait.IsCompleted);
            Assert.Null(wait.Answer);
            Assert.Same(wait, Assert.Single(kernel.GetPendingHumanInput(goal.Id)));
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(repo);
        }
    }

    [Theory]
    [InlineData("conductor")]
    [InlineData("worker")]
    [InlineData("goal-work")]
    public void Execute_OwnerRoundsBeforeMerge_UsesRangeProof(string change)
    {
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            // Seed a real ceiling row before C, then follow C with an integration merge and retighten.
            var authority = Path.Combine(repo, SourceSizeRatchet.SourcePath);
            Directory.CreateDirectory(Path.GetDirectoryName(authority)!);
            File.WriteAllText(authority, "new SourceSizeCeiling(\"src/guarded.cs\", 20),\n");
            ConductorOnlyCandidateRangeTests.Commit(repo);
            var (workspace, kernel, goal, reviewerWait, reviewed) = CreateCandidate(repo, owner: "reviewer");
            var worktree = workspace.ResolveExecutionDirectory(goal.Id);
            LandingExecutorGitFixture.AppendCommit(repo, "upstream.txt", "new main content");
            ConductorOnlyCandidateRangeTests.RunAs(worktree,
                change == "worker" ? "worker" : "MCG Acceptance Gate",
                change == "worker" ? "worker@example.invalid" : "acceptance-gate@localhost",
                "merge", "--no-ff", "main", "-m", "Integrate main before acceptance");
            File.WriteAllText(Path.Combine(worktree, SourceSizeRatchet.SourcePath),
                "new SourceSizeCeiling(\"src/guarded.cs\", 19),\n");
            if (change == "goal-work") File.WriteAllText(Path.Combine(worktree, "src/role-report.txt"), "unreviewed work\n");
            var candidate = ConductorOnlyCandidateRangeTests.Commit(worktree,
                "MCG Acceptance Gate", "acceptance-gate@localhost");
            var developer = Assert.Single(goal.Tasks.Where(task => task.RequiredRole == AgentRole.Developer));
            kernel.RecordDispatchResultCommit(goal.Id, developer.Id, candidate);
            foreach (var role in new[] { AgentRole.Reviewer, AgentRole.Tester })
            {
                var task = kernel.AddTask(goal.Id, role, "Pass owner round on C", AgentCatalog.Default().Agents);
                var started = new DateTimeOffset(2026, 10, 29, 5, 0, 0, TimeSpan.Zero);
                kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord(
                    "codex-cli", "inspect", worktree, started, BaseCommit: reviewed));
                // Exercise landing-time report closure rather than recording-time verdict closure.
                task.RecordVerification(new TaskVerificationRecord(
                    "inspect", worktree, 0, RoleReportEvidenceClosureTests.RoleOutput("pass", "met"), string.Empty,
                    started.AddSeconds(1), WorkerResultPresent: true, ReviewedCommit: reviewed,
                    DispatchStartedAt: started));
                Assert.Equal(VerificationTerminalContractStatus.Valid,
                    WorkerResultBlockers.AssessSubscriptionVerification(task, task.LastVerification!).Status);
                kernel.ReportWorkerTaskProgress(goal.Id, task.Id, WorkTaskStatus.Completed, "Pass round recorded.");
                Assert.Equal(reviewed, task.LastVerification!.ReviewedCommit);
            }
            var testerWait = kernel.RequestHumanInputDeduplicated(goal.Id, developer.Id, "Provide Tester pass",
                kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: "tester",
                plannerIdentity: new PlannerEvidenceIdentity(goal.Id.Value, developer.Id.Value,
                    goal.AuthoritativeBrief.Version, 1, "tester-report"),
                plannerEvidence: new PlannerEvidencePayload(1, "tester-report", "post-implementation", "tester",
                    "Tester pass", "Tester owns; Acceptance executes", null, null, null)).Request;
            var mainBefore = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
            GoalOperationJournal.AcceptancePassed(repo, goal, "conductor:acceptance", candidate, mainBefore,
                "Passed latest candidate", DateTimeOffset.UtcNow);
            ProspectiveEvidenceGateFixture.WriteAttempt(workspace.OrchestratorDirectory,
                goal, candidate, ProspectiveEvidenceGateFixture.PassingRows);
            Assert.Equal(2, kernel.GetPendingHumanInput(goal.Id).Count);
            Assert.Equal(GoalStatus.Verified, goal.Status);

            // The retighten touches shared infrastructure; permit that independent ownership gate
            // so this fixture tests whether the owner evidence waits allow landing.
            var result = LandingExecutor.Execute(kernel, goal, workspace,
                policy: ConductorAutonomyPolicy.Permissive);

            if (change == "conductor")
            {
                Assert.True(result.MainAdvanced, result.Message);
                Assert.IsNotType<LandingDecision.Escalate>(result.Decision);
                Assert.Empty(kernel.GetPendingHumanInput(goal.Id));
                Assert.All(new[] { reviewerWait, testerWait }, wait =>
                {
                    Assert.True(wait.IsCompleted);
                    Assert.Contains($"candidate={reviewed} landing_candidate={candidate}", wait.Answer);
                });
                Assert.Equal(result.MergeCommitSha, LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main"));
            }
            else
            {
                Assert.False(result.MainAdvanced);
                var escalation = Assert.IsType<LandingDecision.Escalate>(result.Decision);
                Assert.Equal(2, escalation.Decision!.Rung);
                Assert.Equal(2, kernel.GetPendingHumanInput(goal.Id).Count);
                Assert.All(new[] { reviewerWait, testerWait }, wait =>
                {
                    Assert.False(wait.IsCompleted);
                    Assert.Null(wait.Answer);
                    Assert.Contains(goal.Timeline, item => item.Kind == ProgressKind.TaskNote &&
                        item.Message == $"ROLE_REPORT_EVIDENCE_SKIPPED request={wait.Id.Value[..8]} reason=owner-candidate-differs");
                });
                Assert.Equal(mainBefore, LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main"));
            }
        }
        finally { LandingExecutorGitFixture.TryDeleteDirectory(repo); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClassEvidence_GroupedReceipt_UsesCandidateBoundSource(bool cohort)
    {
        using var fixture = new ProspectiveEvidenceGateFixture();
        var receipt = ProspectiveEvidenceGateResolverGroupedReceiptTests.Save(fixture,
            GroupedGateTrxSamples.WriteIncidentAndRerun(fixture.Root), cohort);
        var source = RoleReportGateClassEvidence.For(fixture.OrchestratorDirectory, fixture.Goal.Id, fixture.CandidateSha);

        Assert.Equal($"{receipt.Kind} receipt {receipt.ReceiptId}", source(GroupedGateTrxSamples.Selectors[0]));
        Assert.Null(source("AbsentTests"));
        Assert.Null(RoleReportGateClassEvidence.For(fixture.OrchestratorDirectory, fixture.Goal.Id,
            new string('b', 40))(GroupedGateTrxSamples.Selectors[0]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Execute_WrongCandidateOrFailedClass_KeepsWait(bool wrongCandidate)
    {
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            var (workspace, kernel, goal, wait, candidate) = CreateCandidate(repo);
            var mainBefore = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
            var rows = ProspectiveEvidenceGateFixture.PassingRows.ToArray();
            if (!wrongCandidate) rows[^1] = (rows[^1].Name, "Failed");
            ProspectiveEvidenceGateFixture.WriteAttempt(workspace.OrchestratorDirectory,
                goal, wrongCandidate ? mainBefore : candidate, rows);

            var result = LandingExecutor.Execute(kernel, goal, workspace);

            Assert.False(result.MainAdvanced);
            Assert.IsType<LandingDecision.Escalate>(result.Decision);
            Assert.False(wait.IsCompleted);
            Assert.Null(wait.Answer);
            Assert.Contains(goal.Timeline, item => item.Message.EndsWith(
                $"reason=class-not-in-passed-gate:{ProspectiveEvidenceGateFixture.IncidentClass}", StringComparison.Ordinal));
            Assert.Equal(mainBefore, LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main"));
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(repo);
        }
    }

    private static (OrchestratorWorkspace Workspace, AgentOrchestratorKernel Kernel, Goal Goal,
        HumanInputRequest Wait, string Candidate) CreateCandidate(string repo, bool failed = false,
        string owner = "developer", string? tests = null, string criterion = RoleReportEvidenceClosureTests.ReportCriterion)
    {
        // Follow CreateAcceptedCandidate's git/journal sequence; its manual Developer cannot be re-dispatched.
        var workspace = OrchestratorWorkspace.ForDirectory(repo);
        var kernel = new AgentOrchestratorKernel();
        var developer = new TaskSpec(TaskId.New(), "Implement candidate", AgentRole.Developer);
        var goal = kernel.CreateGoal("Close Developer report before landing", [developer]);
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec("Role report evidence",
            [criterion], VerificationClass.TestVerifiable, [], []));
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        LandingExecutorGitFixture.AddGoalBranchCommit(repo, GoalWorktrees.BranchName(goal.Id), "src/role-report.txt", "goal work");
        var candidate = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", GoalWorktrees.BranchName(goal.Id));
        var main = LandingExecutorGitFixture.ReadGit(repo, "rev-parse", "main");
        var started = DateTimeOffset.UtcNow.AddMinutes(-2);
        kernel.RecordTaskDispatch(goal.Id, developer.Id, new TaskDispatchRecord(
            "codex-cli", "implement", repo, started, BaseCommit: main));
        kernel.RecordDispatchResultCommit(goal.Id, developer.Id, candidate);
        var output = RoleReportEvidenceClosureTests.DeveloperOutput(
            tests ?? $"deferred - {ProspectiveEvidenceGateFixture.IncidentClass}").Replace("commit: B", $"commit: {candidate}", StringComparison.Ordinal);
        kernel.RecordDispatchExecutionResult(goal.Id, developer.Id, new TaskVerificationRecord(
            "implement", repo, 0, output, string.Empty, started.AddSeconds(1),
            WorkerResultPresent: true, HasCommittedChanges: true, DispatchStartedAt: started));
        Assert.Equal(WorkTaskStatus.Completed, developer.Status);
        Assert.Equal(GoalStatus.Verified, goal.Status);
        Assert.Empty(goal.CriterionEvidenceObligations);
        if (failed)
        {
            kernel.ReportWorkerTaskProgress(goal.Id, developer.Id, WorkTaskStatus.Failed, "Latest Developer round failed.");
            // Model a passed acceptance candidate with an unsatisfied role report. Reporting failure
            // refreshes goal status; restore Verified so landing reaches the pending-wait hold.
            kernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goal.Id) with { Status = GoalStatus.Verified });
            goal = kernel.GetGoal(goal.Id);
            Assert.Equal(WorkTaskStatus.Failed, goal.FindTask(developer.Id).Status);
        }
        Assert.Equal(GoalStatus.Verified, goal.Status);
        GoalWorktrees.Ensure(repo, goal.Id);
        GoalOperationJournal.AcceptancePassed(repo, goal, "conductor:acceptance", candidate, main,
            "Passed candidate gate", DateTimeOffset.UtcNow.AddMinutes(-1));
        var wait = kernel.RequestHumanInputDeduplicated(goal.Id, developer.Id, "Provide Developer report",
            kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: owner,
            plannerIdentity: new PlannerEvidenceIdentity(goal.Id.Value, developer.Id.Value,
                goal.AuthoritativeBrief.Version, 1, "developer-report"),
            plannerEvidence: new PlannerEvidencePayload(1, "developer-report", "post-implementation", owner,
                "Deferred report", "Developer owns; Acceptance executes", null, null, null)).Request;
        Assert.Equal(wait.TaskId?.Value, wait.PlannerIdentity!.RequestingTaskId);
        return (workspace, kernel, goal, wait, candidate);
    }
}
