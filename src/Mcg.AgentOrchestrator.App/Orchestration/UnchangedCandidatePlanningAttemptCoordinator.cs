using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using PlanningAttempt = Mcg.AgentOrchestrator.App.Orchestration.PreTesterTestImpactPlanAttemptCoordinator;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class UnchangedCandidatePlanningAttemptCoordinator(
    string root, string executionDirectory, string integrationBranch,
    Func<string, Guid, SpawnProcessIdentity?>? launch = null,
    Func<SpawnProcessIdentity, SpawnTrackedProcessStatus>? classifyHolder = null)
{
    private readonly PlanningAttempt _attempts = new(root, executionDirectory, launch, classifyHolder);

    private sealed record Hold(PlanningAttempt.State Status, PlanningAttempt.AttemptKey Key, string Detail)
    {
        internal ConductorAdvanceOutcome.Held ToOutcome(GoalId goal, GoalLifecycleState state)
        {
            var reasonCode = Status switch
            {
                PlanningAttempt.State.Pending => "UNCHANGED_CANDIDATE_PLANNING_PENDING",
                PlanningAttempt.State.Failed => "UNCHANGED_CANDIDATE_PLANNING_FAILED",
                _ => throw new InvalidOperationException($"Cannot hold unchanged-candidate planning in state {Status}.")
            };
            var reason = $"{reasonCode}: goal={goal.Value}; candidate_sha={Key.Candidate.Head}; attempt={Key.Hash}; {Detail}";
            return new ConductorAdvanceOutcome.Held(state, reason)
            {
                Decision = new PolicyDecisionRecord("unchanged-candidate-planning", "Hold", 0, reasonCode,
                    reason, [new("goalId", goal.Value), new("candidateSha", Key.Candidate.Head), new("attempt", Key.Hash)])
            };
        }
    }

    internal ConductorAdvanceOutcome.Held? HoldWhilePlanning(ConductorDriver driver, Goal goal, TickTestImpactPlanMemo memo,
        IEnumerable<TaskSpec> prepared, GoalLifecycleState state)
    {
        var ready = ConductorDriver.ReadyCandidateTasks(goal);
        var readFindingEvidence = ready.Any(task => task.RequiredRole == AgentRole.Reviewer) ||
            prepared.Any(task => task.PendingRetryCause == RetryCause.NewTestFinding && task.FindingEvidenceReviewContinuation is not null);
        if (ready.Length == 0 && !readFindingEvidence)
            return null;

        var requests = new List<TickTestImpactPlanMemo.PlanRequest>();
        if (readFindingEvidence &&
            FindingEvidenceContinuationCoordinator.GetPlanningRequest(goal, executionDirectory, integrationBranch, memo) is { } findingEvidence)
            requests.Add(findingEvidence);

        // A tuple stops at its first missing plan. Once seeded, a later probe can reach the
        // next repository. A single repository can request one raw plan from the identity path.
        var repositories = goal.Repositories?.Keys.Count ?? 1;
        for (var repository = 0; repository < repositories; repository++)
        {
            var identity = memo.CaptureUnchangedCandidatePlan(() => driver._resolveCandidateIdentity(goal));
            if (identity is not null)
                requests.Add(identity);
            if (Prepare(memo, requests) is { } hold)
                return hold.ToOutcome(goal.Id, state);
            if (identity is null)
                break;
            requests.Clear();
        }
        return null;
    }

    private Hold? Prepare(TickTestImpactPlanMemo memo, IEnumerable<TickTestImpactPlanMemo.PlanRequest> requests)
    {
        var plans = new List<(TickTestImpactPlanMemo.PlanRequest Request, PlanningAttempt.StoredPlan Plan)>();
        Hold? pending = null;
        foreach (var request in requests.DistinctBy(request => request.AttemptKey))
        {
            var key = request.AttemptKey;
            var observation = Observe(key);
            switch (observation.Status)
            {
                case PlanningAttempt.State.Failed:
                    return new(observation.Status, key, observation.Detail);
                case PlanningAttempt.State.Pending:
                    pending ??= new(observation.Status, key, observation.Detail);
                    break;
                case PlanningAttempt.State.Completed:
                    plans.Add((request, observation.Result!.Plan!.Value!));
                    break;
                default:
                    throw new InvalidOperationException($"Unknown planning attempt state {observation.Status}.");
            }
        }

        if (pending is not null)
            return pending;
        foreach (var (request, _) in plans)
            if (!request.MatchesCurrentCandidate())
                return new(PlanningAttempt.State.Failed, request.AttemptKey, "Planning inputs changed before use.");
        foreach (var (request, plan) in plans)
            memo.SeedUnchangedCandidatePlan(request.AttemptKey, plan.Restore());
        return null;
    }

    private PlanningAttempt.Observation Observe(PlanningAttempt.AttemptKey key)
    {
        var directory = Path.Combine(root, key.Hash);
        // Keep the writer lease across observation and retirement. The composed coordinator
        // uses the same thread-owned mutex, including when it accounts for a live child.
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
