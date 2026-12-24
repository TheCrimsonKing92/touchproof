using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PendingLandingApprovalHold
{
    internal static ConductorAdvanceResult? ReadResult(
        string? executionDirectory, Goal goal, ConductorAutonomyPolicy policy, Func<string, bool> hasLiveAttempt,
        Func<Goal, (string? BranchHeadSha, string? MainHeadSha)> resolveHeads,
        Func<Goal, IReadOnlyList<string>> readChangedPaths)
    {
        if (executionDirectory is null || hasLiveAttempt(goal.Id.Value))
            return null;

        return ToAdvanceResult(goal, policy,
            FindPendingLandingApprovalHold(executionDirectory, goal, resolveHeads(goal), () => readChangedPaths(goal)));
    }

    internal static ConductorAdvanceResult? ReadResult(
        string? executionDirectory, Goal goal, ConductorAutonomyPolicy policy,
        (string? BranchHeadSha, string? MainHeadSha) heads, IReadOnlyList<string> changedPaths) =>
        ToAdvanceResult(goal, policy, FindPendingLandingApprovalHold(executionDirectory, goal, heads, () => changedPaths));

    private static ConductorAdvanceResult? ToAdvanceResult(
        Goal goal, ConductorAutonomyPolicy policy, ConductorAdvanceOutcome.Held? hold) =>
        hold is null ? null : new ConductorAdvanceResult(goal.Id.Value, goal.Id.Value[..8], policy.Name, hold);

    private static ConductorAdvanceOutcome.Held? FindPendingLandingApprovalHold(
        string? executionDirectory, Goal goal, (string? BranchHeadSha, string? MainHeadSha) heads,
        Func<IReadOnlyList<string>> readChangedPaths)
    {
        var (candidate, main) = heads;
        if (executionDirectory is null || string.IsNullOrWhiteSpace(main) || string.IsNullOrWhiteSpace(candidate))
            return null;

        var approval = Evaluate(executionDirectory, goal.Id.Value, main, candidate, readChangedPaths());
        if (approval is not { Approved: false })
            return null;

        var approveCommand = LandingDenylistOwnerGate.ApproveCommand(goal.Id.Value, candidate);
        return new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, approval.HoldReason)
        {
            Decision = new PolicyDecisionRecord("solo-landing-admission", "Hold", 1,
                "landing-approval-pending", approval.HoldReason, [new PolicyDecisionFact("approveCommand", approveCommand)])
        };
    }

    internal static LandingDenylistOwnerGate.Result? Evaluate(
        string executionDirectory, string goalId, string mainRevision, string candidateRevision,
        IReadOnlyList<string> changedPaths)
    {
        LandingDenylist denylist;
        try
        {
            denylist = LandingExecutor.LoadLandingDenylist(executionDirectory, mainRevision).Denylist;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // An unavailable observation cannot establish an owner-approval hold. Landing still
            // owns its independent, fail-closed policy check before any mutation.
            return null;
        }

        var decisions = CollaborationItemStore.ForDirectory(
            OrchestratorWorkspace.ForDirectory(executionDirectory).OrchestratorDirectory);
        return LandingDenylistOwnerGate.Evaluate(executionDirectory, denylist, decisions,
            goalId, mainRevision, candidateRevision, changedPaths);
    }
}
