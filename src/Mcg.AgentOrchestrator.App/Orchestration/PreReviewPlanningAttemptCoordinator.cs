using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using PlanningAttempt = Mcg.AgentOrchestrator.App.Orchestration.PreTesterTestImpactPlanAttemptCoordinator;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class PreReviewPlanningAttemptCoordinator(
    string root, string executionDirectory, string integrationBranch,
    Func<string, Guid, SpawnProcessIdentity?>? launch = null,
    Func<SpawnProcessIdentity, SpawnTrackedProcessStatus>? classifyHolder = null)
{
    private readonly PlanningAttempt _attempts = new(root, executionDirectory, launch, classifyHolder);

    private sealed record Hold(PlanningAttempt.State Status, PlanningAttempt.AttemptKey Key, string Detail)
    {
        internal PolicyDecisionRecord ToDecisionRecord(GoalId goal)
        {
            var reasonCode = Status switch
            {
                PlanningAttempt.State.Pending => "PRE_REVIEW_PLANNING_PENDING",
                PlanningAttempt.State.Failed => "PRE_REVIEW_PLANNING_FAILED",
                _ => throw new InvalidOperationException($"Cannot hold pre-review planning in state {Status}.")
            };
            var reason = $"{reasonCode}: goal={goal.Value}; candidate_sha={Key.Candidate.Head}; attempt={Key.Hash}; {Detail}";
            return new PolicyDecisionRecord("pre-review-planning", "Hold", 0, reasonCode,
                reason, [new("goalId", goal.Value), new("candidateSha", Key.Candidate.Head), new("attempt", Key.Hash)]);
        }
    }

    internal static (TaskSpec? Reviewer, ConductorAdvanceOutcome.Held? Hold) PrepareReviewer(
        Goal goal, PreReviewPlanningAttemptCoordinator? coordinator, TickTestImpactPlanMemo? memo, GoalLifecycleState fromState)
    {
        var reviewer = goal.Tasks.FirstOrDefault(task => task.RequiredRole == AgentRole.Reviewer);
        if (reviewer is not { Status: WorkTaskStatus.Assigned } ||
            goal.Tasks.TakeWhile(task => task.Id != reviewer.Id).Any(task => task.Status != WorkTaskStatus.Completed))
            return (null, null);

        if (coordinator is null || memo is null || coordinator.ObservePlanning(goal, memo) is not { } hold)
            return (reviewer, null);

        var decision = hold.ToDecisionRecord(goal.Id);
        return (null, new ConductorAdvanceOutcome.Held(fromState, decision.Reason) { Decision = decision });
    }

    private Hold? ObservePlanning(Goal goal, TickTestImpactPlanMemo memo)
    {
        var request = FindingEvidenceContinuationCoordinator.GetPlanningRequest(goal, executionDirectory, integrationBranch, memo);
        if (request is null)
            return null;

        var key = request.AttemptKey;
        var observation = Observe(key);
        switch (observation.Status)
        {
            case PlanningAttempt.State.Pending:
            case PlanningAttempt.State.Failed:
                return new(observation.Status, key, observation.Detail);
            case PlanningAttempt.State.Completed:
                if (!request.MatchesCurrentCandidate())
                    return new(PlanningAttempt.State.Failed, key, "Planning inputs changed before use.");
                memo.SeedUnchangedCandidatePlan(key, observation.Result!.Plan!.Value!.Restore());
                return null;
            default:
                throw new InvalidOperationException($"Unknown planning attempt state {observation.Status}.");
        }
    }

    private PlanningAttempt.Observation Observe(PlanningAttempt.AttemptKey key)
    {
        var directory = Path.Combine(root, key.Hash);
        // The composed coordinator uses the same thread-owned lease for observation.
        using var writer = StorageRetentionMaintenance.TryAcquireAttemptWriterLease(directory, TimeSpan.Zero);
        var observation = _attempts.Observe(key);
        var planningError = observation.Result?.Plan?.Error;
        if (observation.Status != PlanningAttempt.State.Failed && planningError is null)
            return observation;
        if (writer is null)
            return new(PlanningAttempt.State.Pending, "Waiting to retire the planning attempt.");

        var detail = planningError is null ? observation.Detail : $"{planningError.Kind}: {planningError.Message}";
        try
        {
            File.Delete(Path.Combine(directory, "result.json"));
            File.Delete(Path.Combine(directory, "attempt.json"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            detail = $"{detail} Could not retire the planning attempt: {ex.Message}";
        }
        return new(PlanningAttempt.State.Failed, detail);
    }
}
