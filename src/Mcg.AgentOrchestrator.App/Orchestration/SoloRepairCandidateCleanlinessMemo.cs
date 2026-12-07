using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum SoloRepairCandidateCleanliness
{
    Pending,
    Clean,
    Dirty,
    Faulted
}

internal sealed class SoloRepairCandidateCleanlinessMemo(Func<string, string, bool>? check = null)
{
    private readonly object _lock = new();
    private readonly Dictionary<GoalId, Entry> _entries = [];
    private readonly Func<string, string, bool> _check = check ?? SoloRepairRecheckScopeReader.IsCleanCandidate;

    internal Entry ForRevisionPair(GoalId goal, string candidate, string main)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(goal, out var entry) && entry.Candidate == candidate && entry.Main == main)
                return entry;

            return _entries[goal] = new(candidate, main, _check);
        }
    }

    internal Task WhenReady(GoalId goal)
    {
        lock (_lock)
            return _entries[goal].Completion;
    }

    internal sealed class Entry(string candidate, string main, Func<string, string, bool> check)
    {
        private readonly object _lock = new();
        private Task<SoloRepairCandidateCleanliness>? _completion;

        internal string Candidate => candidate;
        internal string Main => main;

        internal Task Completion
        {
            get
            {
                lock (_lock)
                    return _completion ?? throw new InvalidOperationException("The candidate cleanliness check has not started.");
            }
        }

        internal SoloRepairCandidateCleanliness Read(string checkout)
        {
            lock (_lock)
            {
                if (_completion is null)
                {
                    // Keep background git launches out of the tick's ambient census window.
                    using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
                    _completion = Task.Run(() => Check(checkout));
                    return SoloRepairCandidateCleanliness.Pending;
                }

                return _completion.IsCompleted ? _completion.GetAwaiter().GetResult() : SoloRepairCandidateCleanliness.Pending;
            }
        }

        private SoloRepairCandidateCleanliness Check(string checkout)
        {
            try
            {
                return check(checkout, candidate) ? SoloRepairCandidateCleanliness.Clean : SoloRepairCandidateCleanliness.Dirty;
            }
            catch (Exception)
            {
                // A fault is final for this pair and is reported as a non-suppressible scope.
                return SoloRepairCandidateCleanliness.Faulted;
            }
        }
    }
}
