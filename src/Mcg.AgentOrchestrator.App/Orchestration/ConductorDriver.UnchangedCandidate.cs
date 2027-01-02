using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    private ConductEventLogWriter? _candidateIdentityEventWriter;
    private AgentOrchestratorKernel? _unchangedCandidateReinstatementKernel;
    private TickTestImpactPlanMemo? _testImpactPlanMemo;
    internal Func<TickTestImpactPlanMemo> TestImpactPlanMemoFactory { get; set; } = () => new();
    internal UnchangedCandidatePlanningAttemptCoordinator? UnchangedCandidatePlanningAttempts { get; set; }

    internal Func<Goal, (CandidateIdentity? Identity, string Failure)> _resolveCandidateIdentity =
        _ => (null, "resolver-unavailable");

    internal void OverrideCandidateIdentityResolverForTests(Func<Goal, CandidateIdentity?> resolver) =>
        _resolveCandidateIdentity = goal => (resolver(goal), "test-resolver-unavailable");

    internal void OverrideCandidateIdentityResolverForTests(
        Func<Goal, CandidateIdentity?> resolver, AgentOrchestratorKernel kernel)
    {
        OverrideCandidateIdentityResolverForTests(resolver);
        _unchangedCandidateReinstatementKernel = kernel;
    }

    private void ConfigureCandidateIdentity(AgentOrchestratorKernel kernel, OrchestratorWorkspace workspace, bool runAcceptanceAttemptsInCurrentProcess)
    {
        _candidateIdentityEventWriter = new ConductEventLogWriter(workspace.ConductEventsLogPath);
        UnchangedCandidatePlanningAttempts = runAcceptanceAttemptsInCurrentProcess ? null : OwnedChildAttemptCoordinatorFactory.CreateUnchangedCandidatePlanning(workspace);
        var resolve = GoalWorktreeCandidateContext.Configure(kernel, workspace);
        _resolveCandidateIdentity = goal => _testImpactPlanMemo?.ResolveCandidateIdentity(() => resolve(goal)) ?? resolve(goal);
        kernel.ConfigureCandidateIdentityResolver(goal => _resolveCandidateIdentity(goal).Identity);
    }

    internal IReadOnlySet<TaskId> GetUnchangedCandidateExclusions(Goal goal)
    {
        var current = _resolveCandidateIdentity(goal).Identity;
        if (current is null) return new HashSet<TaskId>();
        return ReadyCandidateTasks(goal)
            .Where(task => FindingEvidenceContinuationCoordinator.FindingEvidenceContinuationInvalid(this, goal, task) ||
                UnchangedCandidateRule.Evaluate(goal, task, current) is not null)
            .Select(task => task.Id).ToHashSet();
    }

    internal bool TryRefuseUnchangedCandidateDispatch(
        Goal goal, string goalPrefix, ConductorAutonomyPolicy policy,
        GoalLifecycleState fromState, out ConductorAdvanceResult result)
    {
        result = null!;
        var preparedHold = ConductorTickStepLedger.MeasureWalkSubstep("candidate-finding-hold-before", () =>
            FindingEvidenceContinuationCoordinator.HoldBeforeUnchangedCandidateDispatch(this, goal, fromState, UnchangedCandidatePlanningAttempts, _testImpactPlanMemo));
        if (preparedHold is not null)
        {
            result = MakeResult(goal.Id.Value, goalPrefix, policy, preparedHold);
            return true;
        }
        if (fromState != GoalLifecycleState.WorkspaceReady) { ResetUnchangedCandidateHold(goal.Id); return false; }
        ConductorTickStepLedger.MeasureWalkSubstep("candidate-finding-prepare-ready", () => FindingEvidenceContinuationCoordinator.PrepareReadyFindingEvidenceContinuations(this, goal, policy));
        var ready = ReadyCandidateTasks(goal);
        if (ready.Length == 0) { ResetUnchangedCandidateHold(goal.Id); return false; }
        var readyHold = ConductorTickStepLedger.MeasureWalkSubstep("candidate-finding-hold-invalid", () => FindingEvidenceContinuationCoordinator.HoldInvalidFindingEvidenceContinuation(this, goal, ready, fromState,
            "Finding evidence continuation held: selected evidence no longer qualifies for the recorded review decision."));
        if (readyHold is not null)
        {
            result = MakeResult(goal.Id.Value, goalPrefix, policy, readyHold);
            return true;
        }
        var (identity, failure) = ConductorTickStepLedger.MeasureWalkSubstep("candidate-identity", () => _resolveCandidateIdentity(goal));
        if (identity is null)
        {
            foreach (var task in ready.DistinctBy(candidate => candidate.RequiredRole))
                TryRecordCandidateIdentityFailure(goal.Id, task.RequiredRole, failure);
            ResetUnchangedCandidateHold(goal.Id);
            return false;
        }
        var kernel = _unchangedCandidateReinstatementKernel ?? _cohortKernel ?? _conductorTickKernel;
        var reinstated = new List<UnchangedCandidateReinstatement>();
        if (kernel is not null)
        {
            // Completing Tester can make Reviewer ready on the same tick. Each successful
            // transition removes one task from readiness, bounding this loop by the task count.
            while (true)
            {
                var countBefore = reinstated.Count;
                foreach (var task in ready)
                {
                    if (ConductorTickStepLedger.MeasureWalkSubstep("candidate-unchanged-reinstate", () => kernel.ReinstateUnchangedCandidateVerdict(goal.Id, task.Id, identity)) is { } restored)
                        reinstated.Add(restored);
                }
                goal = kernel.GetGoal(goal.Id);
                ready = ReadyCandidateTasks(goal);
                if (countBefore == reinstated.Count) break;
            }
        }
        if (reinstated.Count > 0)
        {
            ResetUnchangedCandidateHold(goal.Id);
            if (ready.Length == 0)
            {
                result = MakeResult(goal.Id.Value, goalPrefix, policy,
                    new ConductorAdvanceOutcome.Executed(fromState,
                        string.Join(Environment.NewLine, reinstated.Select(item => item.Render()))));
                return true;
            }
        }
        if (ConductorTickStepLedger.MeasureWalkSubstep("candidate-unchanged-admission", () => RecoveryRetryIssuer.CheckAdmission(goal, goalPrefix, policy, fromState, ready, identity, kernel)) is { } escalation)
        {
            result = escalation;
            return true;
        }
        var reasons = ready.Select(task => UnchangedCandidateRule.Evaluate(goal, task, identity)).ToArray();
        if (reasons.Any(reason => reason is null)) { ResetUnchangedCandidateHold(goal.Id); return false; }
        var typed = reasons[0]!;
        var (routed, outcome) = ConductorTickStepLedger.MeasureWalkSubstep("candidate-unchanged-route", () => UnchangedCandidateFindingRoute.EvaluateAndRoute(goal, goalPrefix, policy, fromState, ready[0].Id, typed,
                GetCurrentGoal, _retryTask, ExecuteDispatchAndStart, kernel, _recordTaskNote, RecordEscalation));
        if (routed) ResetUnchangedCandidateHold(goal.Id);
        else TrackUnchangedCandidateHold(goal, ready[0], typed);
        result = outcome;
        return true;
    }

    private FailedGoalRecoveryRetryIssuer RecoveryRetryIssuer =>
        new(ResetUnchangedCandidateHold, RecordEscalation, MakeResult, _unchangedCandidateReinstatementKernel ?? _cohortKernel ?? _conductorTickKernel);

    private void TryRecordCandidateIdentityFailure(GoalId goalId, AgentRole role, string failure)
    {
        try
        {
            _candidateIdentityEventWriter?.Append(
                "candidate-identity-unavailable", goalId.Value,
                $"CANDIDATE_IDENTITY_UNAVAILABLE goal={goalId.Value} role={role} reason={failure}");
        }
        catch (Exception)
        {
            // A diagnostic write cannot block a fail-open dispatch.
        }
    }

    internal static TaskSpec[] ReadyCandidateTasks(Goal goal) => goal.Tasks
        .Where(DispatchReadinessRules.IsSubscriptionStartCandidate)
        .Where(task => DispatchReadinessRules.IsRefinementEligible(goal, task))
        .Where(task => !goal.Tasks.Any(other =>
            DispatchReadinessRules.IsEarlierSdlcStageOf(other.RequiredRole, task.RequiredRole) &&
            other.Status != WorkTaskStatus.Completed))
        .ToArray();
}
