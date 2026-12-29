using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record AuthorLinkedLandedGoal(string GoalId, string Title, string? Commit);

internal static class AuthorLinkedLandedGoals
{
    internal static IReadOnlyList<AuthorLinkedLandedGoal> ForWorkspace(OrchestratorWorkspace workspace, string itemId)
    {
        if (!File.Exists(workspace.SqliteStatePath)) return [];

        var goals = SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath)
            .LoadAsync().GetAwaiter().GetResult().Goals;
        return Collect(itemId, goals, workspace.ExecutionDirectory, workspace.IntegrationBranch);
    }

    internal static IReadOnlyList<AuthorLinkedLandedGoal> Collect(string itemId, IEnumerable<Goal> goals,
        string directory, string integrationBranch)
    {
        var linked = goals.Where(goal => goal.Status == GoalStatus.Completed && goal.SourceBacklogItemId == itemId)
            .OrderBy(goal => goal.Id.Value, StringComparer.Ordinal)
            .Take(10)
            .ToArray();
        if (linked.Length == 0) return [];

        var log = GitCli.Run(directory, "log", $"refs/heads/{integrationBranch}",
            "--format=%H%x09%s", "--grep=^Integrate goal/");
        if (!log.Succeeded || log.DrainTimedOut || !log.ProcessStarted)
            throw new InvalidOperationException($"Cannot read integration history for {integrationBranch}. {log.Error}");

        var candidates = GoalIntegrationEvidenceResolver.ParseCandidates(log.Output);
        return linked.Select(goal => new AuthorLinkedLandedGoal(
            GoalWorktreeLayout.Prefix(goal.Id),
            BoardFillNearDuplicate.GoalTitle(goal.Objective),
            candidates.FirstOrDefault(commit => commit.Subject == $"Integrate {GoalWorktrees.BranchName(goal.Id)}")?.Sha))
            .ToArray();
    }
}
