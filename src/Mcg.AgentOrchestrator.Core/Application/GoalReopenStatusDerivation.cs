namespace Mcg.AgentOrchestrator.Core;

internal enum GoalReopenReason
{
    Activate,
    AddTask,
    ReopenAfterInvalidatedAcceptance,
    UnparkResumedAcceptanceEscalation,
    ReopenTerminalWithNonTerminalTasks,
    ReopenAcceptanceFailedWithRetry
}

internal static class GoalReopenStatusDerivation
{
    // Lifecycle callers own eligibility. The reopen reason alone determines the target.
    internal static GoalStatus Derive(GoalStatus current, GoalReopenReason reason) => reason switch
    {
        GoalReopenReason.Activate or
        GoalReopenReason.AddTask or
        GoalReopenReason.ReopenAfterInvalidatedAcceptance or
        GoalReopenReason.UnparkResumedAcceptanceEscalation or
        GoalReopenReason.ReopenTerminalWithNonTerminalTasks or
        GoalReopenReason.ReopenAcceptanceFailedWithRetry => GoalStatus.Active,
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unknown goal reopen reason.")
    };
}
