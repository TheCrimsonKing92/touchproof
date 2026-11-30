namespace Mcg.AgentOrchestrator.Core;

public static class SoloAcceptanceCorrectionHold
{
    // LatestAcceptanceFailure is null during retry deferral, but the hold text falls back to
    // RetainedAcceptanceFailure. This mismatch can explain why both exits refused goal d90a9afa.
    public static bool IsHeld(Goal goal) =>
        goal.Status == GoalStatus.Verified &&
        goal.RetainedAcceptanceFailure is ({ SoloFailureReceipt: not null } or { AttemptId: not null });
}
