using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class PreReviewRoutingTypedReceiptTests
{
    private const string CandidateSha = "abc1234";
    private const string OtherSha = "fed4321";
    private const string FindingEvidencePrefix = "finding evidence-on-demand:";
    private const string ContractRepairPrefix = "review-finding contract-repair:";

    [Theory]
    [InlineData(FailedGoalFindingObservationKind.FindingEvidenceDeliveryRecorded,
        TaskRetryCauseKind.FindingEvidenceOnDemand, FindingEvidencePrefix)]
    [InlineData(FailedGoalFindingObservationKind.ReviewContractRepairEnvelopeAvailable,
        TaskRetryCauseKind.ReviewFindingContractRepair, ContractRepairPrefix)]
    public void RewordedDisplay_LeavesSuppressedCountAndReviewerRoundUnchanged(
        FailedGoalFindingObservationKind observationKind, TaskRetryCauseKind expectedCause, string prefix)
    {
        var (kernel, goal, reviewer) = CreateGoal();
        kernel.RecordPreReviewMappingEscalationSuppressed(goal.Id, reviewer.Id, CandidateSha, suppressedCount: 1);
        kernel.RecordPreReviewMappingEscalationSuppressed(goal.Id, reviewer.Id, CandidateSha, suppressedCount: 2);
        ApplyRetry(kernel, goal, reviewer, observationKind, $"{prefix} Retry with prepared feedback.");

        var snapshot = kernel.ExportGoalSnapshot(goal.Id);
        var suppressions = snapshot.Timeline.Where(evt => evt.Kind == ProgressKind.PreReviewMappingEscalationSuppressed).ToArray();
        Assert.Equal(
            new PreReviewMappingSuppressionReceipt(goal.Id.Value, reviewer.Id.Value, CandidateSha,
                PreReviewEvidenceDisposition.MappingNeedsInput, SuppressedCount: 2),
            suppressions[^1].PreReviewMappingSuppression);
        var retry = Assert.Single(snapshot.Timeline, evt => evt.Kind == ProgressKind.TaskRetried);
        Assert.Equal(new TaskRetryCauseReceipt(expectedCause), retry.TaskRetryCause);
        AssertRouting(goal, reviewer.Id, expectedSuppressions: 2, expectedRound: 1);

        var timeline = snapshot.Timeline.Select(evt => evt.Kind switch
        {
            ProgressKind.PreReviewMappingEscalationSuppressed when evt == suppressions[^1] =>
                evt with { Message = "The reviewer still needs a test mapping." },
            ProgressKind.TaskRetried => evt with { Message = "Prepared feedback is ready for this task." },
            _ => evt
        }).ToArray();
        var stored = JsonSerializer.Serialize(snapshot with { Timeline = timeline });
        Assert.Contains($"\"Disposition\":\"{PreReviewEvidenceDisposition.MappingNeedsInput}\"", stored, StringComparison.Ordinal);
        Assert.Contains($"\"Cause\":\"{expectedCause}\"", stored, StringComparison.Ordinal);
        var restored = Restore(stored, goal.Id);
        AssertRouting(restored, reviewer.Id, expectedSuppressions: 2, expectedRound: 1);
    }

    [Fact]
    public void UnrelatedTextNamingSuppressionPhrasesOrRetryPrefix_LeavesCountAndRoundUnchanged()
    {
        var (kernel, goal, reviewer) = CreateGoal();
        kernel.RecordPreReviewMappingEscalationSuppressed(goal.Id, reviewer.Id, CandidateSha, suppressedCount: 1);
        AssertRouting(goal, reviewer.Id, expectedSuppressions: 1, expectedRound: 1);

        var unrelated = $"Documentation mentions candidate_sha={CandidateSha}; disposition=MappingNeedsInput.";
        kernel.RecordTaskNote(goal.Id, reviewer.Id, unrelated);
        kernel.RecordFindingEvidenceRequest(goal.Id, reviewer.Id, unrelated);
        kernel.RecordTaskNote(goal.Id, reviewer.Id, $"{FindingEvidencePrefix} Example text for a task note.");

        // This suppression has a valid receipt for another candidate, despite its misleading display.
        kernel.RecordPreReviewMappingEscalationSuppressed(goal.Id, reviewer.Id, OtherSha, suppressedCount: 1);
        var snapshot = kernel.ExportGoalSnapshot(goal.Id);
        var timeline = snapshot.Timeline.ToArray();
        var otherSuppression = Array.FindLastIndex(timeline, evt => evt.Kind == ProgressKind.PreReviewMappingEscalationSuppressed);
        timeline[otherSuppression] = timeline[otherSuppression] with { Message = unrelated };
        var restored = Restore(JsonSerializer.Serialize(snapshot with { Timeline = timeline }), goal.Id);

        AssertRouting(restored, reviewer.Id, expectedSuppressions: 1, expectedRound: 1);
    }

    [Fact]
    public void LegacyProseOnlyTimeline_YieldsHistoricalCountAndRound()
    {
        var (kernel, goal, reviewer) = CreateGoal();
        var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
        kernel.RecordPreReviewMappingEscalationSuppressed(goal.Id, reviewer.Id, CandidateSha, suppressedCount: 1);
        kernel.RecordPreReviewMappingEscalationSuppressed(goal.Id, reviewer.Id, CandidateSha.ToUpperInvariant(), suppressedCount: 2);
        kernel.RecordPreReviewMappingEscalationSuppressed(goal.Id, reviewer.Id, OtherSha, suppressedCount: 1);
        kernel.RecordPreReviewMappingEscalationSuppressed(goal.Id, developer.Id, CandidateSha, suppressedCount: 3);
        kernel.RetryTask(goal.Id, reviewer.Id, $"{FindingEvidencePrefix} Legacy delivery.", RetryCause.CriterionEvidenceOwnerMismatch);
        kernel.RetryTask(goal.Id, reviewer.Id, $"{ContractRepairPrefix} Legacy repair.", RetryCause.CriterionEvidenceOwnerMismatch);
        kernel.RetryTask(goal.Id, reviewer.Id, "Review the updated implementation.", RetryCause.NewSourceFinding);
        kernel.RetryTask(goal.Id, developer.Id, $"{FindingEvidencePrefix} Delivery to the developer.", RetryCause.CriterionEvidenceOwnerMismatch);

        var snapshot = kernel.ExportGoalSnapshot(goal.Id);
        var legacyTimeline = snapshot.Timeline.Select(evt => evt with { PreReviewMappingSuppression = null }).ToArray();
        var oldShape = JsonSerializer.Serialize(snapshot with { Timeline = legacyTimeline });
        Assert.DoesNotContain("\"PreReviewMappingSuppression\"", oldShape, StringComparison.Ordinal);
        Assert.DoesNotContain("\"TaskRetryCause\"", oldShape, StringComparison.Ordinal);
        AssertRouting(Restore(oldShape, goal.Id), reviewer.Id, expectedSuppressions: 2, expectedRound: 3);

        var typedSuppression = snapshot.Timeline.First(evt => evt.PreReviewMappingSuppression is not null);
        var mechanicalRetry = Array.FindIndex(legacyTimeline, evt => evt.Kind == ProgressKind.TaskRetried);
        legacyTimeline[mechanicalRetry] = legacyTimeline[mechanicalRetry] with
        {
            Message = "Prepared evidence delivered to the reviewer.",
            TaskRetryCause = new(TaskRetryCauseKind.FindingEvidenceOnDemand)
        };
        var mixed = snapshot with { Timeline = [.. legacyTimeline, typedSuppression with { Message = "Mapping still needed." }] };
        AssertRouting(Restore(JsonSerializer.Serialize(mixed), goal.Id), reviewer.Id, expectedSuppressions: 3, expectedRound: 3);
    }

    [Fact]
    public void TypedReceiptForOtherCandidateOrReviewerTask_IsNotCounted()
    {
        var (kernel, goal, reviewer) = CreateGoal();
        var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
        kernel.RecordPreReviewMappingEscalationSuppressed(goal.Id, reviewer.Id, CandidateSha, suppressedCount: 1);
        var snapshot = kernel.ExportGoalSnapshot(goal.Id);
        var suppression = snapshot.Timeline.Last();
        var receipt = Assert.IsType<PreReviewMappingSuppressionReceipt>(suppression.PreReviewMappingSuppression);
        var timeline = snapshot.Timeline.Concat(new[]
        {
            suppression with { PreReviewMappingSuppression = receipt with { CandidateSha = OtherSha } },
            suppression with { PreReviewMappingSuppression = receipt with { ReviewerTaskId = developer.Id.Value } },
            suppression with { PreReviewMappingSuppression = receipt with { GoalId = GoalId.New().Value } },
            suppression with { PreReviewMappingSuppression = receipt with { Disposition = PreReviewEvidenceDisposition.Red } }
        }).ToArray();
        var restored = Restore(JsonSerializer.Serialize(snapshot with { Timeline = timeline }), goal.Id);

        AssertRouting(restored, reviewer.Id, expectedSuppressions: 1, expectedRound: 1);
    }

    [Fact]
    public void EvidenceDeliveryToAnotherRole_CarriesReceiptAndCountsTowardReviewerRound()
    {
        var (kernel, goal, reviewer) = CreateGoal();
        var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
        ApplyRetry(kernel, goal, developer, FailedGoalFindingObservationKind.FindingEvidenceDeliveryRecorded,
            "Prepared evidence is ready for the developer.");

        var retry = Assert.Single(goal.Timeline, evt => evt.Kind == ProgressKind.TaskRetried);
        Assert.Equal(developer.Id, retry.TaskId);
        Assert.Equal(new TaskRetryCauseReceipt(TaskRetryCauseKind.FindingEvidenceOnDemand), retry.TaskRetryCause);
        AssertRouting(goal, reviewer.Id, expectedSuppressions: 0, expectedRound: 2);
    }

    private static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Reviewer) CreateGoal()
    {
        var (kernel, goal) = ConductorDriverTests.ReviewGoalWithoutTester();
        return (kernel, goal, goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer));
    }

    private static void ApplyRetry(AgentOrchestratorKernel kernel, Goal goal, TaskSpec task,
        FailedGoalFindingObservationKind kind, string message)
    {
        var facts = new FailedGoalRecoveryFacts(goal.Id, GoalLifecycleState.Failed, 0, 1, 1, "context", [], "terminal");
        var observation = FailedGoalFindingObservation.Routed(kind, task.Id, "attempt", message, warningMessage: null);
        var decision = FailedGoalFindingRecoveryDecision.Decide(facts, observation, "finding");
        var conflict = FailedGoalRetryApplicationExecutor.Apply(goal.Id, task.Id, decision,
            () => throw new InvalidOperationException("Finding retries do not build criterion feedback."),
            (_, _, _) => throw new InvalidOperationException("This retry has no warning."),
            (_, _, _) => throw new InvalidOperationException("Finding retries do not record criterion feedback."),
            (_, _, _, _, _) => throw new InvalidOperationException("This retry must carry a typed receipt."),
            (goalId, taskId, feedback, roundKind, cause, receipt) => kernel.RetryTaskAutomatically(
                goalId, taskId, feedback, cause, retryRoundKind: roundKind, retryCauseReceipt: receipt));
        Assert.Null(conflict);
    }

    private static Goal Restore(string stored, GoalId goalId)
    {
        var snapshot = JsonSerializer.Deserialize<GoalSnapshot>(stored)!;
        var kernel = new AgentOrchestratorKernel();
        kernel.ReplaceGoalWithSnapshot(snapshot);
        return kernel.GetGoal(goalId);
    }

    private static void AssertRouting(Goal goal, TaskId reviewer, int expectedSuppressions, int expectedRound)
    {
        Assert.Equal(expectedSuppressions, ConductorDriver.CountPriorPreReviewMappingSuppressions(goal, reviewer, CandidateSha));
        Assert.Equal(expectedRound, ConductorDriver.GetCurrentReviewerRoundNumber(goal, goal.FindTask(reviewer)));
    }
}
