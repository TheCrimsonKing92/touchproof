using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class SoloRepairMainMergeBaseMemo
{
    private sealed record Entry(string Candidate, string Main, Lazy<bool?> Result);

    private readonly object _lock = new();
    private readonly Dictionary<GoalId, Entry> _entries = [];

    internal bool Read(GoalId goal, string candidate, string main, Func<bool?> check)
    {
        Entry entry;
        lock (_lock)
        {
            if (_entries.TryGetValue(goal, out var cached) && cached.Candidate == candidate && cached.Main == main)
                entry = cached;
            else
                _entries[goal] = entry = new(candidate, main, new(check));
        }

        try
        {
            var result = entry.Result.Value;
            if (result is null)
                RemoveIfCurrent();
            return result.GetValueOrDefault();
        }
        catch
        {
            RemoveIfCurrent();
            throw;
        }

        void RemoveIfCurrent()
        {
            lock (_lock)
                if (_entries.TryGetValue(goal, out var current) && ReferenceEquals(current, entry))
                    _entries.Remove(goal);
        }
    }

    internal static bool? CheckWithGit(string directory, string candidate, string main) =>
        GitCli.Run(directory, "merge-base", candidate, main) is { Succeeded: true, DrainTimedOut: false } mergeBase
            ? mergeBase.Output.Trim() == main
            : null;
}
