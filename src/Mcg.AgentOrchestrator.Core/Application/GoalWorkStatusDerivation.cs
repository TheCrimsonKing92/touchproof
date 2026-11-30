namespace Mcg.AgentOrchestrator.Core;

internal readonly record struct GoalWorkStatusFacts(
    bool IsProtected,
    bool IsParked,
    bool HasBlockingHumanWait,
    bool AllTaskGatesPassed,
    bool WorkOccurred);

internal static class GoalWorkStatusDerivation
{
    // A work occurrence has the same precedence and Active fallback as a refresh.
    internal static GoalStatus Derive(GoalStatus current, GoalWorkStatusFacts facts) => facts switch
    {
        { IsProtected: true } or { IsParked: true } => current,
        { HasBlockingHumanWait: true } => GoalStatus.WaitingForHuman,
        { AllTaskGatesPassed: true } => GoalStatus.Verified,
        _ => GoalStatus.Active
    };
}
