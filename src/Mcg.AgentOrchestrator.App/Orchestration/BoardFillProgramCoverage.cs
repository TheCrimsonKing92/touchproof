using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class BoardFillProgramCoverage
{
    internal sealed record Snapshot(IReadOnlySet<string> Programs,
        IReadOnlyDictionary<string, string> BacklogEpics, IReadOnlyDictionary<string, string> GoalEpics);

    internal static Snapshot? Read(string portfolioPath)
    {
        if (!File.Exists(portfolioPath)) return null;
        try
        {
            var store = PortfolioStore.OpenReadOnly(portfolioPath);
            var memberships = store.ReadProgramMembershipsAsync().GetAwaiter().GetResult();
            return new(memberships.Programs, memberships.BacklogEpics, memberships.GoalEpics);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Coverage is optional when the portfolio is unavailable or awaiting upgrade.
            return null;
        }
    }

    internal static (BacklogItem? Item, string? EpicId, string Why) Select(
        IReadOnlyList<BacklogItem> ordered, IReadOnlyList<Goal> goals, Snapshot? snapshot)
    {
        if (snapshot is { Programs.Count: > 0 })
        {
            var uncovered = new HashSet<string>(snapshot.Programs, StringComparer.Ordinal);
            foreach (var goal in goals)
                if (!goal.IsTerminal && snapshot.GoalEpics.TryGetValue(goal.Id.Value, out var goalEpic))
                    uncovered.Remove(goalEpic);

            foreach (var item in ordered)
                if (snapshot.BacklogEpics.TryGetValue(item.Id, out var epicId) && uncovered.Contains(epicId))
                    return (item, epicId, "coverage");
        }

        var first = ordered.FirstOrDefault();
        return (first, first is null ? null : snapshot?.BacklogEpics.GetValueOrDefault(first.Id), "priority");
    }
}
