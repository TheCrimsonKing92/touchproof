using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class ReviewerEvidenceMainIntegrationTests
{
    private const string SkippedPrefix = "REVIEWER_VERDICT_EVIDENCE_SKIPPED";
    private static readonly DateTimeOffset DispatchTime = new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("main")]
    [InlineData("release")]
    public void ReviewerPassOnConfiguredIntegrationMergeCompletesRequest(string integrationBranch)
    {
        using var repo = new ConductorOnlyCandidateRangeTests.Repository();
        var expected = repo.Reviewed;
        if (integrationBranch == "release") AdvanceRelease(repo);
        repo.Git("merge", "--no-ff", integrationBranch, "-m", "Integrate configured branch");
        var reviewed = repo.Head;
        Assert.Equal($"{expected} {repo.Git("rev-parse", integrationBranch)}", repo.Git("show", "-s", "--format=%P", reviewed));
        Assert.True(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, expected, reviewed, integrationBranch));

        var (kernel, goal, request) = RecordPassingReview(repo.Root, expected, reviewed, integrationBranch);

        Assert.True(request.IsCompleted);
        Assert.Empty(kernel.GetPendingHumanInput(goal.Id));
        var received = Assert.Single(goal.Timeline.Where(item => item.Kind == ProgressKind.HumanInputReceived));
        Assert.Equal(request.TaskId, received.TaskId);
        Assert.Equal(request.Answer, received.Message);
        Assert.Contains($" candidate={reviewed} ", received.Message, StringComparison.Ordinal);
        Assert.EndsWith($" developer_candidate={expected}", received.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(goal.Timeline, item => item.Message.StartsWith(SkippedPrefix, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("release")]
    [InlineData(null)]
    public void ReviewerPassOnMainMergeRequiresMatchingIntegrationBranch(string? integrationBranch)
    {
        using var repo = new ConductorOnlyCandidateRangeTests.Repository();
        AdvanceRelease(repo);
        repo.Merge();
        var reviewed = repo.Head;
        Assert.True(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, repo.Reviewed, reviewed, "main"));
        Assert.False(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, repo.Reviewed, reviewed, "release"));

        var (kernel, goal, request) = RecordPassingReview(repo.Root, repo.Reviewed, reviewed, integrationBranch);

        AssertPendingCandidateMismatch(kernel, goal, request, repo.Reviewed, reviewed);
    }

    [Fact]
    public void ReviewerPassWithChangedGoalDiffLeavesRequestPending()
    {
        using var repo = new ConductorOnlyCandidateRangeTests.Repository();
        repo.Merge();
        var mainMerge = repo.Head;
        Assert.True(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, repo.Reviewed, mainMerge, "main"));
        repo.Write("goal.txt", "Different goal-side work\n");
        var reviewed = ConductorOnlyCandidateRangeTests.Commit(repo.Root);
        Assert.Equal(mainMerge, repo.Git("rev-parse", $"{reviewed}^"));
        Assert.False(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, repo.Reviewed, reviewed, "main"));

        var (kernel, goal, request) = RecordPassingReview(repo.Root, repo.Reviewed, reviewed);

        AssertPendingCandidateMismatch(kernel, goal, request, repo.Reviewed, reviewed);
    }

    [Fact]
    public void RangeRejectsNonAncestorEvenWithEqualGoalDiff()
    {
        using var repo = new ConductorOnlyCandidateRangeTests.Repository();
        var goalBase = repo.Git("merge-base", "main", repo.Reviewed);
        repo.Merge();
        var mainMerge = repo.Head;
        Assert.True(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, repo.Reviewed, mainMerge, "main"));
        Assert.False(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, mainMerge, repo.Reviewed, "main"));

        repo.Git("checkout", "-b", "sibling", goalBase);
        repo.Write("goal.txt", "reviewed goal work\n");
        var sibling = ConductorOnlyCandidateRangeTests.Commit(repo.Root, subject: "Same goal patch on a sibling branch");
        Assert.NotEqual(repo.Reviewed, sibling);
        Assert.Empty(repo.Git("diff", repo.Reviewed, sibling));
        Assert.False(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, sibling, mainMerge, "main"));
    }

    [Fact]
    public void RangeRejectsUnavailableExpectedOrReviewedPatchId()
    {
        using var repo = new ConductorOnlyCandidateRangeTests.Repository();
        var goalBase = repo.Git("merge-base", "main", repo.Reviewed);
        repo.Merge();
        var mainMerge = repo.Head;
        Assert.True(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, repo.Reviewed, mainMerge, "main"));
        Assert.False(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, goalBase, mainMerge, "main"));

        repo.Git("revert", "--no-edit", repo.Reviewed);
        var reverted = repo.Head;
        Assert.Empty(repo.Git("diff", "main", reverted));
        Assert.False(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, repo.Reviewed, reverted, "main"));
        Assert.False(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, goalBase, reverted, "main"));
    }

    [Fact]
    public void RangeRejectsUnresolvableGitInputs()
    {
        using var repo = new ConductorOnlyCandidateRangeTests.Repository();
        repo.Merge();
        var reviewed = repo.Head;
        var missingCommit = new string('0', 40);
        Assert.True(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, repo.Reviewed, reviewed, "main"));
        Assert.False(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, missingCommit, reviewed, "main"));
        Assert.False(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, repo.Reviewed, missingCommit, "main"));
        Assert.False(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, repo.Reviewed, reviewed, "missing"));
        Assert.False(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(
            Path.Combine(repo.Root, "missing"), repo.Reviewed, reviewed, "main"));
    }

    [Fact]
    public void ThrowingCapabilityLeavesRequestPending()
    {
        using var repo = new ConductorOnlyCandidateRangeTests.Repository();
        repo.Merge();
        var reviewed = repo.Head;
        Assert.True(ReviewerEvidenceMainIntegrationRange.IsMainOnlyIntegration(repo.Root, repo.Reviewed, reviewed, "main"));
        var calls = new List<(string Expected, string Reviewed)>();

        var (kernel, goal, request) = RecordPassingReview(repo.Root, repo.Reviewed, reviewed, "main", (expected, candidate) =>
        {
            calls.Add((expected, candidate));
            throw new InvalidOperationException("Git evidence unavailable.");
        });

        Assert.Equal((repo.Reviewed, reviewed), Assert.Single(calls));
        AssertPendingCandidateMismatch(kernel, goal, request, repo.Reviewed, reviewed);
    }

    private static void AdvanceRelease(ConductorOnlyCandidateRangeTests.Repository repo)
    {
        repo.Git("checkout", "-b", "release", $"{repo.Reviewed}^");
        repo.Write("release.txt", "release advancement\n");
        ConductorOnlyCandidateRangeTests.Commit(repo.Root);
        repo.Git("checkout", "goal");
    }

    private static void AssertPendingCandidateMismatch(AgentOrchestratorKernel kernel, Goal goal,
        HumanInputRequest request, string expected, string reviewed)
    {
        Assert.False(request.IsCompleted);
        Assert.Null(request.Answer);
        Assert.Same(request, Assert.Single(kernel.GetPendingHumanInput(goal.Id)));
        Assert.DoesNotContain(goal.Timeline, item => item.Kind == ProgressKind.HumanInputReceived);
        var skipped = Assert.Single(goal.Timeline.Where(item => item.Message.StartsWith(SkippedPrefix, StringComparison.Ordinal)));
        Assert.Equal(ProgressKind.TaskNote, skipped.Kind);
        Assert.Equal($"{SkippedPrefix} request={request.Id.Value[..8]} reason=candidate-differs reviewed={reviewed} expected={expected}",
            skipped.Message);
    }

    private static (AgentOrchestratorKernel Kernel, Goal Goal, HumanInputRequest Request) RecordPassingReview(
        string directory, string expected, string reviewed, string? integrationBranch = "main",
        Func<string, string, bool>? isMainIntegration = null)
    {
        RuntimeHelpers.RunModuleConstructor(typeof(ReviewerEvidenceMainIntegrationRange).Module.ModuleHandle);
        var kernel = new AgentOrchestratorKernel();
        var planner = new TaskSpec(TaskId.New(), "Plan evidence", AgentRole.Planner);
        var developer = new TaskSpec(TaskId.New(), "Implement candidate", AgentRole.Developer);
        var reviewer = new TaskSpec(TaskId.New(), "Inspect diff", AgentRole.Reviewer);
        var goal = kernel.CreateGoal("Close Reviewer evidence after main integration", [planner, developer, reviewer]);
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(
            "Bind evidence to the current candidate", ["Diff inspection is complete."], VerificationClass.TestVerifiable, [], []));
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        kernel.RecordTaskDispatch(goal.Id, developer.Id, new TaskDispatchRecord("codex-cli", "implement", directory, DispatchTime));
        kernel.RecordDispatchResultCommit(goal.Id, developer.Id, expected);
        kernel.ReportWorkerTaskProgress(goal.Id, developer.Id, WorkTaskStatus.Completed, "Candidate is ready.");
        Assert.Equal(expected, developer.LastDispatch!.ResultCommit);

        var identity = new PlannerEvidenceIdentity(goal.Id.Value, planner.Id.Value, goal.AuthoritativeBrief.Version, 1, "diff-inspection");
        var payload = new PlannerEvidencePayload(1, "diff-inspection", "prospective", "reviewer",
            "Inspect diff", "Reviewer owns this evidence", null, null, null);
        var request = kernel.RequestHumanInputDeduplicated(goal.Id, planner.Id, "Provide the diff inspection evidence",
            kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: "reviewer",
            plannerIdentity: identity, plannerEvidence: payload).Request;
        Assert.Same(request, Assert.Single(kernel.GetPendingHumanInput(goal.Id)));

        var startedAt = DispatchTime.AddSeconds(1);
        kernel.RecordTaskDispatch(goal.Id, reviewer.Id, new TaskDispatchRecord("codex-cli", "review", directory, startedAt,
            BaseCommit: reviewed, ReviewerIntegrationBranch: integrationBranch));
        kernel = AgentOrchestratorKernel.FromSnapshot(kernel.ExportSnapshot());
        goal = kernel.GetGoal(goal.Id);
        reviewer = goal.FindTask(reviewer.Id);
        Assert.Equal(integrationBranch, reviewer.LastDispatch!.ReviewerIntegrationBranch);
        request = Assert.Single(kernel.GetPendingHumanInput(goal.Id));
        const string output = """
            WORKER_RESULT:
            files: none
            commands: inspect
            tests: deferred - ReviewerEvidenceMainIntegrationTests
            commit: none
            blockers: none
            findings: []
            touched_anchors: []
            criteria_verdicts: [{"criterion_index":0,"verdict":"met","evidence":"Inspected the goal-side diff."}]
            verdict: pass
            model_fit: fixture/model - adequate - deterministic review
            skills: none
            confidence: high
            END_WORKER_RESULT
            """;
        kernel.RecordDispatchExecutionResult(goal.Id, reviewer.Id, new TaskVerificationRecord(
            "review", directory, 0, output, string.Empty, startedAt.AddSeconds(1),
            WorkerResultPresent: true, DispatchStartedAt: startedAt), reviewerEvidenceMainIntegration: isMainIntegration);
        Assert.Equal(WorkTaskStatus.Completed, reviewer.Status);
        Assert.Equal(reviewed, reviewer.LastVerification!.ReviewedCommit);
        return (kernel, goal, request);
    }
}
