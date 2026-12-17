using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class BuildRootChangeTrigger
{
    private Dictionary<string, GoalStatus> _goals = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<(int Pid, DateTimeOffset Start), TerminalBuildRootOwnerInspection> _owners = [];
    private Dictionary<string, string> _revisions = new(GoalBuildRootIndex.PathComparer);
    private readonly Dictionary<string, string> _deferred = new(GoalBuildRootIndex.PathComparer);

    internal void ContinueDeferred(IEnumerable<GoalBuildRootIndexRow> rows)
    {
        _deferred.Clear();
        foreach (var row in rows)
            _deferred[row.RootPath] = row.Revision;
    }

    internal GoalId[] SnapshotPreviouslyLiveGoals()
        => _goals.Where(pair => !IsTerminal(pair.Value)).Select(pair => new GoalId(pair.Key)).ToArray();

    internal IReadOnlyList<GoalBuildRootIndexRow> Select(
        IReadOnlyList<GoalBuildRootIndexRow> rows,
        IEnumerable<(GoalId Id, GoalStatus Status)> goals,
        IReadOnlySet<string> reconciledPaths,
        Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection> inspect,
        OwnerExitWatchSet? exits = null)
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
            var owner = (Pid: row.ProcessId!.Value, Start: row.StartedAt!.Value);
            var hadOwner = _owners.TryGetValue(owner, out var prior);
            if (!owners.TryGetValue(owner, out var current))
            {
                if (hadOwner && (!prior.ProtectsRoot ||
                    (prior.Liveness == TerminalBuildRootOwnerLiveness.Live && exits?.IsQuiet(owner) == true)))
                {
                    current = prior;
                }
                else
                {
                    current = inspect(owner.Pid, owner.Start);
                    if (current.Liveness == TerminalBuildRootOwnerLiveness.Live)
                        exits?.Admit(owner);
                }
                owners.Add(owner, current);
            }

            var newRevision = !_revisions.TryGetValue(row.RootPath, out var revision) || revision != row.Revision;
            var goalId = row.GoalId!;
            var initiallyTerminal = newRevision && !_goals.ContainsKey(goalId) &&
                observedGoals.TryGetValue(goalId, out var status) && IsTerminal(status);
            var ownerEnded = !current.ProtectsRoot && (newRevision || !hadOwner || prior.ProtectsRoot);
            // A per-sweep cap can spread one change over multiple ticks. Carry only the
            // revision that was deferred, so a replacement cannot inherit old work.
            var pending = _deferred.TryGetValue(row.RootPath, out var deferredRevision) && deferredRevision == row.Revision;
            if (!reconciledPaths.Contains(row.RootPath) && current.Liveness != TerminalBuildRootOwnerLiveness.Unknown &&
                (changedGoals.Contains(goalId) || initiallyTerminal || ownerEnded || pending))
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

internal sealed class TempArtifactEndTrigger
{
    private readonly HashSet<TempArtifactOwner> _observedEnded = [];

    internal IReadOnlyList<TempArtifactOwner> SelectEndedOwners(IReadOnlyList<TempArtifactOwner> owners,
        Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection> inspect,
        OwnerExitWatchSet? exits = null)
    {
        _observedEnded.IntersectWith(owners);
        var ended = new List<TempArtifactOwner>();
        foreach (var owner in owners)
        {
            var identity = (owner.ProcessId, owner.StartedAt);
            if (_observedEnded.Contains(owner) || exits?.IsQuiet(identity) == true)
                continue;

            var inspection = inspect(owner.ProcessId, owner.StartedAt);
            if (inspection.ProtectsRoot)
            {
                if (inspection.Liveness == TerminalBuildRootOwnerLiveness.Live)
                    exits?.Admit(identity);
                continue;
            }
            _observedEnded.Add(owner);
            ended.Add(owner);
        }
        return ended;
    }
}
