using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ParallelAcceptanceLifecycleEligibility
{
    internal static bool IsParallelAcceptanceInputEligible(Goal goal, ConductorDriver driver,
        AgentOrchestratorKernel kernel, HashSet<string> completedGoals, HashSet<string> escalatedGoals) =>
        IsParallelAcceptanceLifecycleEligible(goal, driver) &&
        goal.Status is GoalStatus.Verified or GoalStatus.Verifying &&
        AcceptancePrecheck.HasCompletedPassedVerificationForAllTasks(goal) &&
        SliceBatchParentExecutionGuard.TryDescribeStreamCompleteHold(goal) is null &&
        !ConductorDriver.HasPendingDeferredNoChangeEvidence(goal) &&
        ConductorDependencyHoldEvaluator.Evaluate(goal, completedGoals, escalatedGoals, kernel, out _) is null &&
        VerifiedAcceptanceEscalationDecision.TryHasUnresolvedPersistedVerifiedAcceptanceEscalation(goal, driver) == false;

    internal static bool IsParallelAcceptanceLifecycleEligible(
        Goal goal,
        ConductorDriver driver)
    {
        if (!driver.ParallelAcceptanceEnabled)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(driver.ExecutionDirectory))
        {
            return true;
        }

        try
        {
            var journal = GoalOperationJournal.Read(driver.ExecutionDirectory, goal.Id);
            return !GoalOperationJournal.HasRetiredTerminalDisposition(journal) &&
                !GoalOperationJournal.HasMergeEvidenceTerminalDisposition(journal);
        }
        catch
        {
            return true;
        }
    }

}
