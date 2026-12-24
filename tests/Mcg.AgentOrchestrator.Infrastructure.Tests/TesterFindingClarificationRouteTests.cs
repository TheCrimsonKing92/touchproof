using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Xunit;
using static ConductorDriverSharedHelpers;

public sealed class TesterFindingClarificationRouteTests
{
    private const string WaiverFindingId = "waiver-projection-answer-index-contract";
    private const string AmendmentFindingId = "amendment-inherited-ownership-sentence-boundary";

    [Theory]
    [InlineData(WaiverFindingId)]
    [InlineData(AmendmentFindingId)]
    public void NoFileFixtureOpensOneSpecClarificationNamingStableId(string stableId)
    {
        var scenario = new Scenario();
        scenario.RecordTesterFindings(NoFileFixture(stableId));
        var merged = Assert.Single(scenario.MergedFindings);
        Assert.Equal(stableId, merged.StableId);
        Assert.Equal(ReviewFindingConvergence.NoFileAnchor, merged.Location.File);

        var observation = scenario.ObserveRecovery();

        var request = Assert.Single(scenario.Requests);
        Assert.False(request.IsCompleted);
        Assert.Null(request.TaskId);
        Assert.Equal(HumanWaitKind.SpecClarification, request.Kind);
        Assert.True(request.IsAnswerRequired);
        Assert.False(request.IsAutoDefaultable);
        Assert.False(request.IsDismissible);
        AssertNamesFinding(request, merged);
        Assert.Equal(FailedGoalFindingObservationKind.FindingStagnationDecisionRecorded, observation.Kind);
        Assert.Contains($"request={request.Id.Value}", observation.Evidence);
    }

    [Fact]
    public void RepeatedRecoveryPassReusesRequestAndStartsNoRetry()
    {
        var scenario = new Scenario();
        scenario.RecordTesterFindings(NoFileFixture(WaiverFindingId), NoFileFixture(AmendmentFindingId));
        var roundBefore = scenario.RetryRound;

        scenario.ObserveRecovery();
        var firstRequest = Assert.Single(scenario.Requests);
        Assert.False(firstRequest.IsCompleted);
        Assert.All(scenario.MergedFindings, finding => AssertNamesFinding(firstRequest, finding));
        Assert.NotNull(firstRequest.BlockerFingerprint);
        Assert.EndsWith($":{scenario.Tester.Id.Value}:{AmendmentFindingId},{WaiverFindingId}", firstRequest.BlockerFingerprint);
        Assert.Empty(scenario.Retries);
        Assert.Equal(roundBefore, scenario.RetryRound);

        var secondObservation = scenario.ObserveRecovery();
        var secondRequest = Assert.Single(scenario.Requests);
        Assert.False(secondRequest.IsCompleted);
        Assert.Equal(firstRequest.Id, secondRequest.Id);
        Assert.Contains($"request={firstRequest.Id.Value}", secondObservation.Evidence);
        Assert.Empty(scenario.Retries);
        Assert.Equal(roundBefore, scenario.RetryRound);
    }

    [Theory]
    [InlineData("src/Mcg.AgentOrchestrator.Core/Application/CriterionWaiverProjection.cs", AgentRole.Developer, RetryCause.NewSourceFinding)]
    [InlineData("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/GateTestObligationEvaluatorWaiverTests.cs", AgentRole.Tester, RetryCause.NewTestFinding)]
    public void SourceAndTestLocatedFindingsKeepExistingRoutesWithoutHumanRequest(string file, AgentRole targetRole, RetryCause cause)
    {
        var scenario = new Scenario();
        var finding = NoFileFixture(WaiverFindingId) with { Location = new(file, "Fixture:42") };
        scenario.RecordTesterFindings(finding);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(scenario.Advance());

        var retry = Assert.Single(scenario.Retries);
        Assert.Equal(scenario.Goal.Tasks.Single(task => task.RequiredRole == targetRole).Id, retry.Task);
        Assert.Equal(cause, retry.Cause);
        Assert.Empty(scenario.Requests);
    }

    [Theory]
    [InlineData(FindingCategory.AcceptanceOwned)]
    [InlineData(FindingCategory.TestEvidence)]
    public void AcceptanceOwnedAndTypedEvidenceRequestFindingsOpenNoRequest(FindingCategory category)
    {
        var scenario = new Scenario();
        var finding = NoFileFixture(WaiverFindingId) with
        {
            Category = category,
            EvidenceRequest = category == FindingCategory.TestEvidence
                ? new FindingEvidenceRequest([new("Infrastructure.Tests", "ConductorDriverTests")])
                : null
        };
        scenario.RecordTesterFindings(finding);
        var merged = Assert.Single(scenario.MergedFindings);
        Assert.Equal(category, merged.Category);
        Assert.Equal(ReviewFindingConvergence.NoFileAnchor, merged.Location.File);
        if (category == FindingCategory.TestEvidence) Assert.NotNull(merged.EvidenceRequest);

        Assert.Empty(TesterFindingClarificationRoute.Select(scenario.Goal, scenario.MergedFindings));
        scenario.Advance();

        Assert.Empty(scenario.Requests);
    }

    private static void AssertNamesFinding(HumanInputRequest request, ReviewFinding finding) =>
        Assert.Contains($"stable_id={finding.StableId} category={FindingCategoryJsonConverter.ToWireValue(finding.Category)} description={finding.Description}",
            request.Question);

    private static ReviewFinding NoFileFixture(string stableId) => stableId == WaiverFindingId
        ? new(stableId, ReviewFindingState.Open, new(ReviewFindingConvergence.NoFileAnchor, "CriterionWaiverProjection:42"),
            "Use the same answer index in the waiver projection and the delivered specification.",
            FindingSeverity.Blocking, FindingCategory.SpecDefect)
        : new(stableId, ReviewFindingState.Open, new("../outside/PlannerBriefAmendmentBriefEditor.cs", "Apply:31"),
            "Preserve the sentence boundary of the inherited ownership instruction during amendment.",
            FindingSeverity.Blocking, FindingCategory.SpecDefect);

    private sealed class Scenario
    {
        private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Permissive;
        private static readonly IReadOnlyList<string> LandingFileScopes = ["src/Changed.cs"];
        private readonly AgentOrchestratorKernel _kernel;
        private readonly ConductorDriver _driver;

        internal Goal Goal { get; }
        internal TaskSpec Tester { get; }
        internal IReadOnlyList<ReviewFinding> MergedFindings => Tester.LastVerification!.MergedReviewFindings!;
        internal IEnumerable<HumanInputRequest> Requests => _kernel.HumanInputRequests.Where(request => request.GoalId == Goal.Id);
        internal List<(TaskId Task, RetryCause Cause)> Retries { get; } = [];
        internal int RetryRound => ReviewRetryCapReceipt.Create(Goal, Policy.ReviewAutoRetryStopRound, Policy.ReviewAutoRetryLifetimeMultiplier).Round;

        internal Scenario()
        {
            (_kernel, Goal) = SoftwareGoal();
            Tester = Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
            var developer = Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
            PassVerification(_kernel, Goal, developer, hasCommittedChanges: true);
            _driver = MakeDriver(
                getLandingFileScopes: _ => LandingFileScopes,
                getPreReviewEvidenceContext: _ => NoPreReviewContext("0123456789abcdef0123456789abcdef01234567"),
                retryTaskWithCause: (goalId, taskId, note, roundKind, cause) =>
                {
                    var task = _kernel.RetryTaskAutomatically(goalId, taskId, note, cause, retryRoundKind: roundKind);
                    Retries.Add((taskId, cause));
                    return task;
                });
            _driver._conductorTickKernel = _kernel;
        }

        internal void RecordTesterFindings(params ReviewFinding[] findings)
        {
            DispatchTask(_kernel, Goal, Tester, "test");
            var stdout = string.Join(Environment.NewLine,
                "WORKER_RESULT:", "files: none", "commands: test", "tests: pass - focused tests passed",
                "commit: none", "blockers: none", $"findings: {JsonSerializer.Serialize(findings)}",
                "touched_anchors: []", "verdict: needs-work", "model_fit: fixture/model - adequate - finding fixture",
                "skills: none", "confidence: high", "END_WORKER_RESULT");
            _kernel.RecordDispatchExecutionResult(Goal.Id, Tester.Id, new TaskVerificationRecord(
                "test", @"C:\tmp", 0, stdout, "", DateTimeOffset.UtcNow,
                StandardOutputPath: @"C:\tmp\tester.out.log", WorkerResultPresent: true));
            Assert.Equal(WorkTaskStatus.Failed, Tester.Status);
            Assert.Null(Tester.LastVerification!.ReviewFindingContractViolation);
        }

        internal FailedGoalFindingObservation ObserveRecovery()
        {
            Assert.True(_driver.TryObserveVerifyingFindingRecovery(Goal, Policy, LandingFileScopes, out var observation));
            return observation;
        }

        internal ConductorAdvanceOutcome Advance() => _driver.AdvanceOnce(Goal, Policy).Outcome;
    }
}
