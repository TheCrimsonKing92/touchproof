namespace Mcg.AgentOrchestrator.Core;

public static class SoloAcceptanceCorrectionHold
{
    public static bool IsHeld(Goal goal) =>
        goal.Status == GoalStatus.Verified &&
        goal.LatestAcceptanceFailure is ({ SoloFailureReceipt: not null } or { AttemptId: not null });
}
