using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static ConductorDriverSharedHelpers;
using static FailedRoundCheckpointFixture;

// Parallel-safe. Each case owns its Git repository, worktree, kernel, and focused evidence artifacts.
public sealed class PostIntegrationFindingRerunTests
{
    private const string GreenId = "baseline-comparison";
    private const string RedId = "independent-regression";
    private const string GreenClass = nameof(PostIntegrationFindingRerunTests);
    private const string RedClass = nameof(ConductorConflictIntegrationAdmissionTests);

    [Fact]
    public void MergeTurnsRoutedFindingGreen_SkipsDeveloperAndAdvancesToTester()
    {
        using var fixture = new Fixture();
        fixture.Route(GreenId);
        fixture.AdvanceMain(fixBaseline: true);

        fixture.Advance();

        var mergeSha = fixture.AssertIntegrated();
        Assert.Empty(fixture.Dispatches);
        Assert.Equal([(GreenClass, mergeSha)], fixture.Reruns);
        fixture.AssertResolved(GreenId, mergeSha);
        Assert.Equal(WorkTaskStatus.Completed, fixture.Developer.Status);
        Assert.Equal(mergeSha, fixture.Developer.LastVerification?.ReviewedCommit);
        Assert.Null(fixture.Developer.LastDispatch);
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Tester.Status);
        Assert.Null(fixture.Tester.LastVerification);

        fixture.Advance();

        Assert.Equal([AgentRole.Tester], fixture.Dispatches);
    }

    [Fact]
    public void RoutedFindingStillRedAfterMerge_DispatchesDeveloper()
    {
        using var fixture = new Fixture();
        fixture.Route(GreenId);
        fixture.AdvanceMain(fixBaseline: false);

        fixture.Advance();

        var mergeSha = fixture.AssertIntegrated();
        Assert.Equal([(GreenClass, mergeSha)], fixture.Reruns);
        Assert.Equal([AgentRole.Developer], fixture.Dispatches);
        Assert.Contains(GreenId, Assert.Single(fixture.DispatchFeedback), StringComparison.Ordinal);
        Assert.Equal(ReviewFindingState.Open, fixture.Finding(GreenId).State);
        Assert.Empty(fixture.GreenReceipts);
    }

    [Fact]
    public void MixedFindings_DispatchesDeveloperForRedOnly()
    {
        using var fixture = new Fixture();
        fixture.Route(GreenId, RedId);
        fixture.AdvanceMain(fixBaseline: true);

        fixture.Advance();

        var mergeSha = fixture.AssertIntegrated();
        Assert.Equal([(GreenClass, mergeSha), (RedClass, mergeSha)], fixture.Reruns);
        Assert.Equal([AgentRole.Developer], fixture.Dispatches);
        var feedback = Assert.Single(fixture.DispatchFeedback);
        Assert.Contains(RedId, feedback, StringComparison.Ordinal);
        Assert.DoesNotContain(GreenId, feedback, StringComparison.Ordinal);
        fixture.AssertResolved(GreenId, mergeSha);
        Assert.Equal(ReviewFindingState.Open, fixture.Finding(RedId).State);
    }

    [Fact]
    public void NoRoutedFocusedFinding_KeepsIntegrationAndDispatchUnchanged()
    {
        using var fixture = new Fixture();
        fixture.AdvanceMain(fixBaseline: true);

        fixture.Advance();

        fixture.AssertIntegrated();
        Assert.Equal([AgentRole.Developer], fixture.Dispatches);
        Assert.Empty(fixture.Reruns);
        Assert.Empty(fixture.GreenReceipts);
    }

    [Fact]
    public void GreenArmWithSkippedSelection_LeavesFindingAssigned()
    {
        using var fixture = new Fixture { SkipSelection = true };
        fixture.Route(GreenId);
        fixture.AdvanceMain(fixBaseline: true);

        fixture.Advance();

        Assert.Equal([(GreenClass, fixture.AssertIntegrated())], fixture.Reruns);
        Assert.Equal([AgentRole.Developer], fixture.Dispatches);
        Assert.Contains(GreenId, Assert.Single(fixture.DispatchFeedback), StringComparison.Ordinal);
        Assert.Empty(fixture.GreenReceipts);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = ConductorDriverTests.CreateTempDirectory();
        private readonly string _repository;
        private readonly string _worktree;
        private readonly AgentOrchestratorKernel _kernel = new();
        private readonly Goal _goal;
        private readonly ConductorDriver _driver;
        private readonly string _originalSha;
        private const string BaselinePath = "focused-baseline.txt";

        internal TaskSpec Developer { get; } = new(TaskId.New(), "Implement the change", AgentRole.Developer);
        internal TaskSpec Tester { get; } = new(TaskId.New(), "Verify the change", AgentRole.Tester);
        internal List<AgentRole> Dispatches { get; } = [];
        internal List<string> DispatchFeedback { get; } = [];
        internal List<(string Class, string Sha)> Reruns { get; } = [];
        internal bool SkipSelection { get; init; }

        internal IEnumerable<FindingEvidenceRequestReceipt> GreenReceipts => _goal.Timeline
            .Select(entry => entry.FindingEvidenceRequest)
            .OfType<FindingEvidenceRequestReceipt>()
            .Where(receipt => receipt.Decision == FindingEvidenceRequestReceiptDecision.CandidateRerunGreen);

        internal Fixture()
        {
            _repository = Path.Combine(_root, "repository");
            FailedRoundCheckpointRepositoryTemplate.CopyTo(_repository, Path.Combine(_root, "no-hooks"));
            CommitFile(_repository, BaselinePath, "old baseline");
            _goal = _kernel.CreateGoal("Post-integration finding rerun", [Developer, Tester]);
            _kernel.ActivateGoal(_goal.Id, DefaultAgents());
            _worktree = GoalWorktrees.Ensure(_repository, _goal.Id);
            // A source change keeps the Tester applicable after the Developer completes.
            Directory.CreateDirectory(Path.Combine(_worktree, "src"));
            CommitFile(_worktree, "src/CandidateImplementation.cs", "internal static class CandidateImplementation { }");
            _originalSha = Git(_worktree, "rev-parse", "HEAD");

            _driver = new ConductorDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true), getRunningPaidWorkerCount: () => 0,
                createWorkspace: _ => _worktree, dispatchAndStart: StartDispatch,
                startRecordedDispatches: null, buildServerShutdown: null,
                runAcceptanceVerification: _ => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                runAdvisorySemanticAcceptance: null, retryTask: null, recordTaskNote: null,
                recordCriterionRetryFeedback: null, clearCriterionRetryFeedback: null,
                rebaseOntoMain: _ => throw new InvalidOperationException("Unexpected acceptance rebase."),
                land: (_, _) => throw new InvalidOperationException("Unexpected landing."),
                afterSuccessfulLanding: null, record: _ => { },
                cleanup: _ => throw new InvalidOperationException("Unexpected cleanup."),
                writeEscalation: (_, _, reason) => throw new InvalidOperationException(reason), classifyChangeRisk: _ => null,
                runFocusedEvidence: (_, request) => RunEvidence(request),
                getPreReviewEvidenceContext: _ => NoPreReviewContext(Git(_worktree, "rev-parse", "HEAD")),
                focusedEvidenceAttemptCoordinator: new ConductorParallelAcceptanceAttemptCoordinator(
                    Path.Combine(_root, "attempts"), TrunkBranchName.Default, runInline: true, acquireStableSlotLease: (_, _) => null),
                recordFindingEvidenceRun: (goal, task, message) => _kernel.RecordFindingEvidenceRun(goal, task, message),
                integrateMainBeforeDeveloperDispatch: goal =>
                    ConductorDriver.IntegrateMainBeforeDeveloperDispatch(_repository, goal, TrunkBranchName.Default),
                executionDirectory: _repository);
        }

        internal void Route(params string[] ids)
        {
            PassVerification(_kernel, _goal, Developer, hasCommittedChanges: true);
            var findings = ids.Select(id => EvidenceFindingWithRequest($"Repair {id}", id,
                classes: [id == GreenId ? GreenClass : RedClass])).ToArray();
            var receipts = findings.Select(finding => new FindingEvidenceReceipt(
                $"original-{finding.StableId}", _originalSha, finding.EvidenceRequest!, true, false, "original focused run failed")).ToArray();
            findings = findings.Select((finding, index) => finding with
            {
                EvidenceOutcome = new FindingEvidenceOutcome(true, receipts[index].ReceiptId, ResultReason: FindingEvidenceOutcomeReason.ValidEvidence)
            }).ToArray();
            _kernel.RecordTaskVerification(_goal.Id, Tester.Id, new TaskVerificationRecord(
                "original focused evidence", _worktree, 1, "original focused run failed", "", DateTimeOffset.UtcNow,
                ReviewedCommit: _originalSha, MergedReviewFindings: findings, FindingEvidenceReceipts: receipts));

            var message = AutoReviewRetryConvergenceBriefBuilder.BuildConvergenceBrief(1, AgentRole.Tester, Tester.Id,
                "delivered finding evidence", AgentRole.Developer, "requesting task verification history",
                findings.Select(finding => $"stable_id: {finding.StableId}; {finding.Description}"),
                findings.Select(finding => finding.Location.File)) + Environment.NewLine +
                $"candidate_sha={_originalSha}; receipt_ids={string.Join(',', receipts.Select(receipt => receipt.ReceiptId))}";
            _kernel.RetryTaskAutomatically(_goal.Id, Developer.Id, message, RetryCause.NewSourceFinding);
            Assert.Null(Tester.LastVerification);
        }

        internal void AdvanceMain(bool fixBaseline)
        {
            CommitFile(_repository, "main-update.txt", "main advanced");
            if (fixBaseline) CommitFile(_repository, BaselinePath, "updated baseline");
        }

        internal void Advance()
        {
            _driver.BeginTick(_kernel);
            Assert.IsType<ConductorAdvanceOutcome.Executed>(_driver.AdvanceOnce(_goal, ConductorAutonomyPolicy.Permissive).Outcome);
        }

        internal string AssertIntegrated()
        {
            Assert.Equal(_originalSha, Git(_worktree, "rev-parse", "HEAD^1"));
            Assert.Equal(Git(_repository, "rev-parse", TrunkBranchName.Default), Git(_worktree, "rev-parse", "HEAD^2"));
            return Git(_worktree, "rev-parse", "HEAD");
        }

        internal ReviewFinding Finding(string id) => Assert.Single(Tester.VerificationHistory
            .SelectMany(record => record.MergedReviewFindings ?? []), finding => finding.StableId == id);

        internal void AssertResolved(string id, string mergeSha)
        {
            var terminal = Assert.Single(GreenReceipts);
            Assert.Equal(mergeSha, terminal.CandidateSha);
            Assert.Equal($"original-{id}", terminal.OriginalReceiptId);
            var finding = Finding(id);
            Assert.Equal(ReviewFindingState.Resolved, finding.State);
            Assert.Equal("candidate-rerun-green", finding.EvidenceOutcome?.DecisionReason);
            Assert.Equal(terminal.ReceiptId, finding.EvidenceOutcome?.ReceiptId);
            Assert.Contains(Tester.VerificationHistory.SelectMany(record => record.FindingEvidenceReceipts ?? []),
                receipt => receipt.ReceiptId == terminal.ReceiptId && receipt.CandidateSha == mergeSha);
        }

        private DispatchStartOutcome StartDispatch(Goal goal)
        {
            var task = goal.Tasks.First(task => task.Status == WorkTaskStatus.Assigned);
            Dispatches.Add(task.RequiredRole);
            if (task.RequiredRole == AgentRole.Developer && task.LatestRetryAt is not null)
                DispatchFeedback.Add(goal.Timeline.Last(entry => entry.TaskId == task.Id && entry.Kind == ProgressKind.TaskRetried).Message);
            return DispatchStartOutcome.Started();
        }

        private FocusedEvidenceRunResult RunEvidence(string request)
        {
            var testClass = request.Split(':', 2)[1].Split('~')[^1];
            var sha = Git(_worktree, "rev-parse", "HEAD");
            Reruns.Add((testClass, sha));
            if (testClass != GreenClass || File.ReadAllText(Path.Combine(_worktree, BaselinePath)) != "updated baseline")
                return CandidateRedFindingEvidence(request, sha, $"{testClass}.Runs");

            var green = ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(_root, request, sha, [testClass]);
            var arm = green.Arms!.Single(item => item.Arm == FindingEvidenceArm.Candidate);
            return green with
            {
                Accepted = true, Passed = true, OutcomeReason = FindingEvidenceOutcomeReason.ValidEvidence,
                Arms = [arm with
                {
                    Accepted = true, Passed = true, Disposition = FindingEvidenceArmDisposition.Green,
                    NotRunSelections = SkipSelection ? [new("Infrastructure.Tests", testClass)] : null
                }]
            };
        }

        private static void CommitFile(string directory, string path, string content)
        {
            File.WriteAllText(Path.Combine(directory, path), content);
            Git(directory, "add", "--", path);
            Git(directory, "commit", "-m", $"Update {path}");
        }

        public void Dispose()
        {
            Git(_repository, "worktree", "remove", "--force", _worktree);
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
    }
}
