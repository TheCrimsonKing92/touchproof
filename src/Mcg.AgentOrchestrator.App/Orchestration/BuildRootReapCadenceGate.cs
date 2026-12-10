using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class BuildRootChangeTrigger
{
    private Dictionary<string, GoalStatus> _goals = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<(int Pid, DateTimeOffset Start), TerminalBuildRootOwnerInspection> _owners = [];
    private Dictionary<string, string> _revisions = new(GoalBuildRootIndex.PathComparer);

    internal GoalId[] SnapshotPreviouslyLiveGoals()
        => _goals.Where(pair => !IsTerminal(pair.Value)).Select(pair => new GoalId(pair.Key)).ToArray();

    internal IReadOnlyList<GoalBuildRootIndexRow> Select(
        IReadOnlyList<GoalBuildRootIndexRow> rows,
        IEnumerable<(GoalId Id, GoalStatus Status)> goals,
        IReadOnlySet<string> reconciledPaths,
        Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection> inspect)
    {
        var observedGoals = goals.DistinctBy(goal => goal.Id.Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(goal => goal.Id.Value, goal => goal.Status, StringComparer.OrdinalIgnoreCase);
        var changedGoals = observedGoals.Where(pair =>
            _goals.TryGetValue(pair.Key, out var previous) && previous != pair.Value)
            .Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var owners = new Dictionary<(int Pid, DateTimeOffset Start), TerminalBuildRootOwnerInspection>();
        var selected = new List<GoalBuildRootIndexRow>();
        foreach (var row in rows)
        {
            if (!row.HasOwner)
                continue;
            var owner = (row.ProcessId!.Value, row.StartedAt!.Value);
            var hadOwner = _owners.TryGetValue(owner, out var prior);
            if (!owners.TryGetValue(owner, out var current))
            {
                current = hadOwner && !prior.ProtectsRoot ? prior : inspect(owner.Item1, owner.Item2);
                owners.Add(owner, current);
            }

            var newRevision = !_revisions.TryGetValue(row.RootPath, out var revision) || revision != row.Revision;
            var goalId = row.GoalId!;
            var initiallyTerminal = newRevision && !_goals.ContainsKey(goalId) &&
                observedGoals.TryGetValue(goalId, out var status) && IsTerminal(status);
            var ownerEnded = !current.ProtectsRoot && (newRevision || !hadOwner || prior.ProtectsRoot);
            if (!reconciledPaths.Contains(row.RootPath) && current.Liveness != TerminalBuildRootOwnerLiveness.Unknown &&
                (changedGoals.Contains(goalId) || initiallyTerminal || ownerEnded))
                selected.Add(row);
        }

        // Held or temporarily unavailable goals can reappear. Keep their last known
        // lifecycle state while they have indexed roots.
        foreach (var row in rows)
            if (row.GoalId is { } id && _goals.TryGetValue(id, out var previous))
                observedGoals.TryAdd(id, previous);
        _goals = observedGoals;
        _owners = owners;
        _revisions = rows.ToDictionary(row => row.RootPath, row => row.Revision, GoalBuildRootIndex.PathComparer);
        return selected;
    }

    private static bool IsTerminal(GoalStatus status) =>
        status is GoalStatus.Completed or GoalStatus.Cancelled or GoalStatus.Superseded;
}
