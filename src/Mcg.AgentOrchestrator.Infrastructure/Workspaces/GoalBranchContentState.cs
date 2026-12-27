namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum GoalBranchContentState
{
    NotChecked,
    NoCommitsAhead,
    EquivalentToMain,
    AbsentFromMain,
    Inconclusive
}
