using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

public sealed class ConductorDriverTestsUnchangedCandidateFindingRoute
{
    private const int CrossTickHangFailsafeMilliseconds = 30_000;

    private static readonly ReviewFinding OwnerJob = Finding(
        "owner-job-name-lost-across-conductor-generations", "Retain the owner job name across conductor generations.",
        FindingCategory.Correctness, "Conductor.Restart");
    private static readonly ReviewFinding PreReviewHolder = Finding(
        "pre-review-holder-adopted-as-gate", "Keep the pre-review holder out of gate adoption.",
        FindingCategory.CodeQuality, "Conductor.Adopt");
    private static readonly ReviewFinding OperatorFinding = Finding(
        "operator-custody", "Ask the operator to resolve custody.",
        FindingCategory.OperatorOwned, "Conductor.Handoff");

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void ReviewerNeedsWorkAfterTesterEvidenceRetryDispatchesDeveloperWithinOneTick(bool mixedOwnership)
    {
        var scenario = new Scenario();
        scenario.CompleteReview(mixedOwnership ? [PreReviewHolder, OperatorFinding, OwnerJob] : [PreReviewHolder, OwnerJob]);
        scenario.RetryTesterForEvidence();

        var executed = Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance().Outcome);

        var retry = Assert.Single(scenario.Retries);
        Assert.Equal(scenario.Developer.Id, retry.TaskId);
        Assert.Equal(RetryCause.NewSourceFinding, retry.Cause);
        Assert.Contains($"stable_id: {OwnerJob.StableId}; {OwnerJob.Description}", retry.Guidance, StringComparison.Ordinal);
        Assert.Contains($"stable_id: {PreReviewHolder.StableId}; {PreReviewHolder.Description}", retry.Guidance, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorFinding.StableId, retry.Guidance, StringComparison.Ordinal);
        Assert.Equal(scenario.Developer.Id, Assert.Single(scenario.DispatchedTasks));
        Assert.Empty(scenario.Escalations);
        Assert.Equal(DispatchStartPolicy.StageName, executed.Decision!.Stage);
        Assert.Equal("Proceed", executed.Decision.Action);
        var route = Assert.Single(scenario.RouteDecisions);
        Assert.Equal("Route", route.Action);
        var ids = Assert.Single(route.Facts, fact => fact.Name == "routedFindingIds").Value;
        Assert.Equal(new[] { OwnerJob.StableId, PreReviewHolder.StableId }, JsonSerializer.Deserialize<string[]>(ids));
    }

    [Xunit.Fact(Timeout = CrossTickHangFailsafeMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void AdmittedDeveloperRetryKeepsDispatchDeferralAndStartsOnNextTick()
    {
        var scenario = new Scenario(deferFirstDispatch: true);
        scenario.CompleteReview([OwnerJob]);
        scenario.RetryTesterForEvidence();

        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(scenario.Advance().Outcome);

        Assert.Equal("fixture provider cooldown", held.Reason);
        Assert.Equal(ConductorHoldOwner.DurableOutbox, held.Owner);
        Assert.Null(held.TypedReason);
        Assert.Equal(DispatchStartPolicy.StageName, held.Decision!.Stage);
        Assert.Equal("start-deferred", held.Decision.DiscriminatingEvidence);
        Assert.Equal(RetryCause.NewSourceFinding, Assert.Single(scenario.Retries).Cause);
        Assert.Equal(WorkTaskStatus.Assigned, scenario.Developer.Status);
        Assert.Equal("Route", Assert.Single(scenario.RouteDecisions).Action);
        Assert.Empty(scenario.DispatchedTasks);
        Assert.Empty(scenario.Escalations);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance().Outcome);
        Assert.Equal(scenario.Developer.Id, Assert.Single(scenario.DispatchedTasks));
        Assert.Single(scenario.Retries);
        Assert.Single(scenario.RouteDecisions);
        Assert.Empty(scenario.Escalations);
    }

    [Xunit.Fact(Timeout = CrossTickHangFailsafeMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void SameReviewerVerdictHoldsAndEscalatesAfterRoutedDeveloperCompletesUnchanged()
    {
        var scenario = new Scenario();
        scenario.CompleteReview([OwnerJob]);
        scenario.RetryTesterForEvidence();
        Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance().Outcome);
        scenario.CompleteRoutedDeveloperAndTester();

        AssertExistingHold(scenario.Advance(), scenario.Reviewer, "needs-work");
        AssertExistingHold(scenario.Advance(), scenario.Reviewer, "needs-work");
        Assert.Empty(scenario.Escalations);
        AssertExistingHold(scenario.Advance(), scenario.Reviewer, "needs-work");

        Assert.Contains("consecutive_holds=3", Assert.Single(scenario.Escalations), StringComparison.Ordinal);
        Assert.Single(scenario.Retries);
        Assert.Single(scenario.RouteDecisions);
        Assert.Equal(scenario.Developer.Id, Assert.Single(scenario.DispatchedTasks));
    }

    [Xunit.Theory]
    [Xunit.InlineData("reviewer-passed")]
    [Xunit.InlineData("tester-role")]
    [Xunit.InlineData("no-open-blocking")]
    [Xunit.InlineData("operator-owned")]
    public void NonRoutableHeldVerdictKeepsExistingHold(string shape)
    {
        var scenario = new Scenario(testerNeedsWork: shape == "tester-role");
        switch (shape)
        {
            case "reviewer-passed":
                scenario.CompleteReview(null);
                scenario.RepeatUnchanged(scenario.Reviewer);
                break;
            case "tester-role":
                scenario.RepeatUnchanged(scenario.Tester);
                break;
            case "no-open-blocking":
                scenario.CompleteReview([]);
                scenario.RetryTesterForEvidence();
                break;
            case "operator-owned":
                scenario.CompleteReview([OperatorFinding]);
                scenario.RetryTesterForEvidence();
                break;
            default:
                throw new ArgumentException($"Unknown hold shape {shape}.", nameof(shape));
        }

        var heldTask = shape == "tester-role" ? scenario.Tester : scenario.Reviewer;
        var verdict = shape == "reviewer-passed" ? "passed" : "needs-work";
        AssertExistingHold(scenario.Advance(), heldTask, verdict);
        Assert.Empty(scenario.Retries);
        Assert.Empty(scenario.DispatchedTasks);
        Assert.Empty(scenario.Escalations);
    }

    [Xunit.Fact]
    public void OperatorOwnedNeedsWorkHoldsThenEscalatesWithNamedReason()
    {
        var scenario = new Scenario();
        scenario.CompleteReview([OperatorFinding]);
        scenario.RetryTesterForEvidence();

        AssertExistingHold(scenario.Advance(), scenario.Reviewer, "needs-work");
        AssertExistingHold(scenario.Advance(), scenario.Reviewer, "needs-work");
        Assert.Empty(scenario.Escalations);
        AssertExistingHold(scenario.Advance(), scenario.Reviewer, "needs-work");

        var reason = Assert.Single(scenario.Escalations);
        Assert.StartsWith("UNCHANGED_CANDIDATE role=Reviewer verdict=needs-work", reason, StringComparison.Ordinal);
        Assert.Contains("consecutive_holds=3", reason, StringComparison.Ordinal);
        Assert.Empty(scenario.Retries);
        Assert.Empty(scenario.DispatchedTasks);
    }

    [Xunit.Theory(Timeout = CrossTickHangFailsafeMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    [Xunit.InlineData(true, "developer-retry-refused: fixture retry refused")]
    [Xunit.InlineData(false, "developer-retry-not-admitted")]
    public void RefusedDeveloperRetryEscalatesInSameTick(bool throws, string failure)
    {
        var scenario = new Scenario(refuseRetry: throws, skipRetryAdmission: !throws);
        scenario.CompleteReview([OwnerJob, PreReviewHolder]);
        scenario.RetryTesterForEvidence();

        var escalated = Assert.IsType<ConductorAdvanceOutcome.Escalated>(scenario.Advance().Outcome);

        Assert.StartsWith("UNCHANGED_CANDIDATE_FINDING_ROUTE_FAILED", escalated.Reason, StringComparison.Ordinal);
        Assert.Contains(failure, escalated.Reason, StringComparison.Ordinal);
        Assert.Contains(scenario.Developer.Id.Value, escalated.Reason, StringComparison.Ordinal);
        Assert.Equal("Route", escalated.Decision!.Action);
        Assert.Equal(scenario.Developer.Id, Assert.Single(scenario.Retries).TaskId);
        Assert.Equal(escalated.Reason, Assert.Single(scenario.Escalations));
        Assert.Empty(scenario.DispatchedTasks);

        var repeated = Assert.IsType<ConductorAdvanceOutcome.Escalated>(scenario.Advance().Outcome);
        Assert.Equal(escalated.Reason, repeated.Reason);
        Assert.Single(scenario.Escalations);
    }

    [Xunit.Fact]
    public void ReviewRetryCapEscalatesBeforeIssuingDeveloperRetry()
    {
        var scenario = new Scenario();
        scenario.CompleteReview([OwnerJob]);
        scenario.RetryTesterForEvidence();

        var policy = ConductorAutonomyPolicy.Conservative with { ReviewAutoRetryStopRound = 1 };
        var escalated = Assert.IsType<ConductorAdvanceOutcome.Escalated>(scenario.Advance(policy).Outcome);

        Assert.StartsWith("UNCHANGED_CANDIDATE_FINDING_ROUTE_FAILED", escalated.Reason, StringComparison.Ordinal);
        Assert.EndsWith("reason=review-retry-cap", escalated.Reason, StringComparison.Ordinal);
        Assert.Equal("Route", escalated.Decision!.Action);
        Assert.Equal(escalated.Reason, Assert.Single(scenario.Escalations));
        Assert.Empty(scenario.Retries);
        Assert.Empty(scenario.DispatchedTasks);
    }

    private static void AssertExistingHold(ConductorAdvanceResult result, TaskSpec task, string verdict)
    {
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        var reason = Assert.IsType<UnchangedCandidateHoldReason>(held.TypedReason);
        Assert.Equal(task.RequiredRole, reason.Role);
        Assert.Equal(task.Id, reason.PriorVerdictTaskId);
        Assert.Equal(verdict, reason.PriorVerdict);
        Assert.Equal(reason.Render(), held.Reason);
        Assert.Equal("Hold", held.Decision!.Action);
        Assert.Equal(6, held.Decision.Facts.Count);
    }

    private static ReviewFinding Finding(string id, string description, FindingCategory category, string anchor) =>
        new(id, ReviewFindingState.Open, new ReviewFindingLocation("src/Conductor.cs", anchor), description,
            Category: category);

    private sealed class Scenario
    {
        private const string Candidate = "aaaa1111";
        private const string Worker = "fixture-worker";
        private const string Directory = @"C:\repo";
        private readonly TestClock _clock = new();
        private readonly CandidateIdentity _identity = new("patch", "base", "manifest");
        private readonly AgentOrchestratorKernel _kernel;
        private readonly Goal _goal;
        private readonly ConductorDriver _driver;

        internal TaskSpec Developer { get; } = new(TaskId.New(), "Implement", AgentRole.Developer);
        internal TaskSpec Tester { get; } = new(TaskId.New(), "Test", AgentRole.Tester);
        internal TaskSpec Reviewer { get; } = new(TaskId.New(), "Review", AgentRole.Reviewer);
        internal List<(TaskId TaskId, string Guidance, RetryCause Cause)> Retries { get; } = [];
        internal List<TaskId> DispatchedTasks { get; } = [];
        internal List<string> Escalations { get; } = [];
        internal IEnumerable<PolicyDecisionRecord> RouteDecisions => _goal.Timeline
            .Select(evt => evt.TickOutcome?.Decision)
            .OfType<PolicyDecisionRecord>()
            .Where(decision => decision.Stage == UnchangedCandidatePolicy.StageName && decision.Action == "Route");

        internal Scenario(bool refuseRetry = false, bool testerNeedsWork = false,
            bool deferFirstDispatch = false, bool skipRetryAdmission = false)
        {
            _kernel = new AgentOrchestratorKernel(_clock);
            _goal = _kernel.CreateGoal("Route retained Reviewer findings", [Developer, Tester, Reviewer]);
            _kernel.ActivateGoal(_goal.Id, ConductorDriverTests.DefaultAgents());
            Verify(Developer, "ok");
            if (testerNeedsWork)
                CompleteVerification(Tester, [OwnerJob]);
            else
                Verify(Tester, "ok");
            _driver = ConductorDriverTests.MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                dispatchAndStart: goal =>
                {
                    if (deferFirstDispatch)
                    {
                        deferFirstDispatch = false;
                        return DispatchStartOutcome.Deferred("fixture provider cooldown") with
                        {
                            HoldOwner = ConductorHoldOwner.DurableOutbox
                        };
                    }

                    var task = Assert.Single(ConductorDriver.ReadyCandidateTasks(goal));
                    DispatchedTasks.Add(task.Id);
                    _kernel.RecordTaskDispatch(goal.Id, task.Id,
                        new TaskDispatchRecord("fixture", Worker, Directory, _clock.UtcNow, CandidateIdentity: _identity));
                    return DispatchStartOutcome.Started();
                },
                retryTaskWithCause: (goalId, taskId, guidance, round, cause) =>
                {
                    Retries.Add((taskId, guidance, cause));
                    if (refuseRetry)
                        throw new InvalidOperationException("fixture retry refused");
                    if (skipRetryAdmission)
                        return Developer;
                    return _kernel.RetryTaskAutomatically(goalId, taskId, guidance, cause, retryRoundKind: round);
                },
                recordTaskNote: (goalId, taskId, note) => _kernel.RecordTaskNote(goalId, taskId, note),
                writeEscalation: (_, _, reason) => Escalations.Add(reason));
            _driver.OverrideCandidateIdentityResolverForTests(_ => _identity, _kernel);
        }

        internal void CompleteReview(ReviewFinding[]? findings) => CompleteVerification(Reviewer, findings);

        private void CompleteVerification(TaskSpec task, ReviewFinding[]? findings)
        {
            var blockers = findings is null ? "none" : "A correction remains.";
            var verdict = findings is null ? "pass" : "needs-work";
            Verify(task, string.Join('\n',
                "WORKER_RESULT:", $"blockers: {blockers}", $"findings: {JsonSerializer.Serialize(findings ?? [])}",
                "touched_anchors: []",
                "criteria_verdicts: [{\"criterion_index\":0,\"verdict\":\"met\",\"evidence\":\"fixture\"}]",
                $"verdict: {verdict}", "END_WORKER_RESULT"), exitCode: findings is null ? 0 : 1);
            Assert.Equal(findings is null ? "passed" : verdict,
                UnchangedCandidateVerdict.Derive(_goal, task, task.LastVerification!));
            Assert.Equal(findings is null ? WorkTaskStatus.Completed : WorkTaskStatus.Failed, task.Status);
        }

        internal void RetryTesterForEvidence()
        {
            var verifier = Reviewer.LastVerification!;
            var evidenceFinding = Finding("tester-evidence", "Confirm the focused check.",
                FindingCategory.TestCoverage, "Conductor.Tick");
            var request = new FindingEvidenceRequest([new FindingEvidenceSelection("Infrastructure.Tests", "ConductorDriverTests")]);
            var receipt = new FindingEvidenceReceipt("tester-evidence-receipt", Candidate, request,
                Accepted: true, Passed: true, Summary: "Focused check passed.");
            var delivery = ConductorDriver.BuildCappedFindingEvidenceDeliveryRetry(
                _goal, Tester, Candidate, [evidenceFinding], [receipt.ReceiptId], receipt.Summary);

            _kernel.RetryTaskAutomatically(_goal.Id, Tester.Id, delivery.Evidence, RetryCause.NewTestFinding);
            Assert.True(Reviewer.LatestRetryInherited);
            Assert.Null(Reviewer.LastVerification);
            Assert.Same(verifier, Assert.Single(Reviewer.VerificationHistory));
            _clock.Advance();
            Verify(Tester, "ok", [receipt]);

            Assert.Equal(WorkTaskStatus.Completed, Tester.Status);
            Assert.Equal(_identity, Tester.LastVerification!.CandidateIdentity);
            Assert.Equal(GoalLifecycleState.WorkspaceReady,
                GoalLifecycle.ResolveState(_goal, new GoalLifecycleFacts(WorkspaceExists: true)));
        }

        internal void RepeatUnchanged(TaskSpec task) =>
            _kernel.RetryTask(_goal.Id, task.Id, "Repeat without new input.", RetryCause.UnchangedContextRepeat);

        internal void CompleteRoutedDeveloperAndTester()
        {
            Assert.Equal(Developer.Id, Assert.Single(DispatchedTasks));
            RecordVerification(Developer, "ok");
            Verify(Tester, "ok");
            Assert.Equal(WorkTaskStatus.Completed, Developer.Status);
            Assert.Equal(WorkTaskStatus.Completed, Tester.Status);
        }

        internal ConductorAdvanceResult Advance(ConductorAutonomyPolicy? policy = null) =>
            _driver.AdvanceOnce(_goal, policy ?? ConductorAutonomyPolicy.Conservative);

        private void Verify(TaskSpec task, string output, FindingEvidenceReceipt[]? receipts = null, int exitCode = 0)
        {
            _kernel.RecordTaskDispatch(_goal.Id, task.Id,
                new TaskDispatchRecord("fixture", Worker, Directory, _clock.UtcNow, CandidateIdentity: _identity));
            RecordVerification(task, output, receipts, exitCode);
        }

        private void RecordVerification(TaskSpec task, string output, FindingEvidenceReceipt[]? receipts = null, int exitCode = 0)
        {
            _clock.Advance();
            _kernel.RecordTaskVerification(_goal.Id, task.Id,
                new TaskVerificationRecord(Worker, Directory, exitCode, output, "", _clock.UtcNow, WorkerResultPresent: true,
                    ReviewedCommit: Candidate, CandidateIdentity: _identity, FindingEvidenceReceipts: receipts));
            _clock.Advance();
        }
    }

    private sealed class TestClock : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        internal void Advance() => UtcNow = UtcNow.AddSeconds(1);
    }
}
