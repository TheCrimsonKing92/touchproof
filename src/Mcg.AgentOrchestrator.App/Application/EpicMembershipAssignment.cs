using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Application;

internal static class EpicMembershipAssignment
{
    public static void AssignGoalIfMissing(
        OrchestratorWorkspace workspace, string goalId, string epicId, bool reportExisting = false)
    {
        var path = workspace.PortfolioStorePath;
        var membership = File.Exists(path)
            ? PortfolioStore.OpenReadOnly(path).GetGoalMembershipAsync(goalId).GetAwaiter().GetResult()
            : null;
        if (membership is null)
            AssignAfterCommit(workspace, PortfolioMemberKind.Goal, goalId, epicId);
        else if (reportExisting && membership.EpicId == epicId)
            PrintGoalAssignment(goalId, epicId);
    }

    public static bool AssignNewGoalInStateTransaction(OrchestratorWorkspace workspace, string goalId, string epicId)
    {
        try
        {
            // Non-SQLite repositories still use the durable-delivery contract supplied by their adapter.
            return PortfolioStore.TryAssignNewGoalInStateTransaction(workspace.SqliteStatePath, workspace.PortfolioStorePath, goalId, epicId);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            throw AssignmentFailure("goal", goalId, epicId, ex);
        }
    }

    public static void AssignAfterCommit(
        OrchestratorWorkspace workspace, PortfolioMemberKind kind, string memberId, string? epicId)
    {
        if (epicId is null)
            return;
        var memberKind = kind == PortfolioMemberKind.Goal ? "goal" : "backlog";
        try
        {
            var store = new PortfolioStore(workspace.PortfolioStorePath);
            if (kind == PortfolioMemberKind.Goal)
            {
                store.AssignGoalToEpicAsync(memberId, epicId).GetAwaiter().GetResult();
                PrintGoalAssignment(memberId, epicId);
            }
            else
            {
                store.AssignBacklogItemToEpicAsync(memberId, epicId).GetAwaiter().GetResult();
                Console.WriteLine($"Assigned backlog item {memberId[..8]} to epic {epicId[..8]}");
            }
        }
        catch (Exception ex)
        {
            var failure = AssignmentFailure(memberKind, memberId, epicId, ex);
            if (kind == PortfolioMemberKind.Goal)
                throw failure;
            Console.WriteLine($"{failure.Message} recover: epic-assign {memberId} {epicId}");
        }
    }

    public static void PrintGoalAssignment(string goalId, string epicId) =>
        Console.WriteLine($"Assigned goal {goalId[..8]} to epic {epicId[..8]}");

    public static InvalidOperationException AssignmentFailure(string kind, string memberId, string epicId, Exception failure)
    {
        var reason = OneLineText.Flatten(failure.Message);
        return new InvalidOperationException($"EPIC_ASSIGN_FAILED {kind} {memberId} epic={epicId} reason={reason}", failure);
    }
}

internal sealed class GoalEpicRequiredException(string reason, Exception? inner = null)
    : InvalidOperationException(
        $"GOAL_EPIC_REQUIRED {reason} Supply --epic <id-or-title> or assign the source backlog item with epic-assign <backlog-id> <epic>.",
        inner);
