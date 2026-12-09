using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using ChangedDeclarations = Mcg.AgentOrchestrator.App.Orchestration.RecoveryFailureSourceChangedPathResolver.ChangedDeclarations;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class RecoveryFailureSourceChangedPathReads
{
    private readonly object _gate = new();
    private readonly Dictionary<GoalId, Entry> _entries = [];

    internal sealed class Entry(RecoveryFailureSourceVerdictMemo.RevisionPair revisions)
    {
        internal RecoveryFailureSourceVerdictMemo.RevisionPair Revisions { get; } = revisions;
        internal Task<ChangedDeclarations>? Read { get; set; }
    }

    internal Entry? Observe(GoalId goalId, RecoveryFailureSourceVerdictMemo.RevisionPair? revisions)
    {
        lock (_gate)
        {
            if (revisions is not { } pair)
            {
                _entries.Remove(goalId);
                return null;
            }

            if (_entries.TryGetValue(goalId, out var entry) && entry.Revisions == pair)
                return entry;

            entry = new Entry(pair);
            _entries[goalId] = entry;
            return entry;
        }
    }

    internal ChangedDeclarations? TryRead(
        GoalId goalId, Entry entry, Func<Func<ChangedDeclarations>> prepareRead)
    {
        lock (_gate)
        {
            if (_entries.GetValueOrDefault(goalId) != entry)
                return null;

            if (entry.Read is not { } read)
            {
                read = Task.Run(prepareRead());
                entry.Read = read;
                // A superseded entry may never have another consumer to observe its fault.
                _ = read.ContinueWith(static task => { _ = task.Exception; },
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return null;
            }

            if (!read.IsCompleted)
                return null;

            // Propagate the original failure and let a later tick retry the read.
            if (!read.IsCompletedSuccessfully)
                entry.Read = null;
            return read.GetAwaiter().GetResult();
        }
    }

    internal bool TryPublish(GoalId goalId, Entry entry, Action publish)
    {
        lock (_gate)
        {
            if (_entries.GetValueOrDefault(goalId) != entry)
                return false;

            publish();
            return true;
        }
    }

    internal void Discard(GoalId goalId, Entry entry)
    {
        lock (_gate)
        {
            if (_entries.GetValueOrDefault(goalId) == entry)
                _entries.Remove(goalId);
        }
    }

    internal void RetainLiveGoals(IReadOnlyCollection<Goal> goals)
    {
        lock (_gate)
        {
            if (_entries.Count == 0)
                return;

            var retained = new HashSet<GoalId>();
            foreach (var goal in goals)
            {
                if (_entries.ContainsKey(goal.Id) && goal.Status != GoalStatus.Completed &&
                    !GoalStatusSemantics.ExcludesFromConductorWorkingSet(goal.Status))
                    retained.Add(goal.Id);
            }

            foreach (var goalId in _entries.Keys.ToArray())
            {
                if (!retained.Contains(goalId))
                    _entries.Remove(goalId);
            }
        }
    }

    internal Task? ReadForTests(GoalId goalId)
    {
        lock (_gate)
            return _entries.GetValueOrDefault(goalId)?.Read;
    }
}

internal static class LandingFileScopeLoaders
{
    internal static (
        Func<Goal, IReadOnlyList<string>> ReadLandingScopes,
        Func<Goal, Func<IReadOnlyList<string>>> PrepareRecoveryRead) Create(
        string directory, string integrationBranch, Func<Goal, IReadOnlyList<string>> inferRecordedScopes)
    {
        IReadOnlyList<string> ReadLandingScopes(GoalId goalId, Func<IReadOnlyList<string>> inferScopes)
        {
            var worktreePath = GoalWorktrees.TryResolve(directory, goalId);
            var changedFiles = worktreePath is null
                ? Array.Empty<string>()
                : GoalAcceptanceEvidenceBundleBuilder.GetChangedFiles(worktreePath, integrationBranch);
            return changedFiles.Length == 0 ? inferScopes() : changedFiles;
        }

        return (
            goal => ConductorTickStepLedger.MeasureWithinWalk("walk-changed-files",
                () => ReadLandingScopes(goal.Id, () => inferRecordedScopes(goal))),
            goal =>
            {
                // Capture the fallback's mutable goal and task metadata before scheduling the git read.
                var recordedScopes = inferRecordedScopes(goal);
                var goalId = goal.Id;
                return () => ReadLandingScopes(goalId, () => recordedScopes);
            });
    }
}
