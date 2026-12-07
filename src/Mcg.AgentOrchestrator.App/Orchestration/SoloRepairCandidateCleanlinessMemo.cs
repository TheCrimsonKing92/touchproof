using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum SoloRepairCandidateCleanliness
{
    Pending,
    Clean,
    Dirty,
    Faulted
}

internal sealed class SoloRepairCandidateCleanlinessMemo(
    Func<string, string, bool>? check = null,
    Func<string, string, bool>? headCheck = null)
{
    private readonly object _lock = new();
    private readonly Dictionary<GoalId, Entry> _entries = [];
    private readonly Func<string, string, bool> _check = check ?? SoloRepairRecheckScopeReader.IsCleanCandidate;
    private readonly Func<string, string, bool> _headCheck = headCheck ?? SoloRepairRecheckScopeReader.HasCandidateHead;

    internal Entry ForRevisionPair(GoalId goal, string candidate, string main)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(goal, out var entry) && entry.Candidate == candidate && entry.Main == main)
                return entry;

            return _entries[goal] = new(candidate, main, _check, _headCheck);
        }
    }

    internal Task WhenReady(GoalId goal)
    {
        lock (_lock)
            return _entries[goal].Completion;
    }

    internal Task WhenHeadReady(GoalId goal)
    {
        lock (_lock)
            return _entries[goal].HeadCompletion;
    }

    internal sealed class Entry(
        string candidate, string main, Func<string, string, bool> check, Func<string, string, bool> headCheck)
    {
        private readonly object _lock = new();
        private Task<SoloRepairCandidateCleanliness>? _completion;
        private Task<SoloRepairCandidateCleanliness>? _headCompletion;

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

        internal Task HeadCompletion
        {
            get
            {
                lock (_lock)
                    return _headCompletion ?? throw new InvalidOperationException("The candidate head check has not started.");
            }
        }

        internal SoloRepairCandidateCleanliness Read(string checkout) =>
            Read(checkout, check, ref _completion);

        internal SoloRepairCandidateCleanliness ReadHead(string checkout) =>
            Read(checkout, headCheck, ref _headCompletion);

        private SoloRepairCandidateCleanliness Read(
            string checkout, Func<string, string, bool> check, ref Task<SoloRepairCandidateCleanliness>? completion)
        {
            lock (_lock)
            {
                if (completion is null)
                {
                    // Keep background git launches out of the tick's ambient census window.
                    using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
                    completion = Task.Run(() => Check(checkout, check));
                    return SoloRepairCandidateCleanliness.Pending;
                }

                return completion.IsCompleted ? completion.GetAwaiter().GetResult() : SoloRepairCandidateCleanliness.Pending;
            }
        }

        private SoloRepairCandidateCleanliness Check(string checkout, Func<string, string, bool> check)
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
