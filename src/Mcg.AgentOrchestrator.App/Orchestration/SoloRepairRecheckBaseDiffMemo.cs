using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum SoloRepairRecheckBaseDiffStatus
{
    Pending,
    Completed,
    Faulted
}

internal sealed record SoloRepairRecheckBaseDiff(
    SoloRepairRecheckBaseDiffStatus Status, string DiffOutput = "", string? UnknownReason = null, string? Error = null)
{
    internal static SoloRepairRecheckBaseDiff Pending { get; } = new(SoloRepairRecheckBaseDiffStatus.Pending);
}

internal sealed class SoloRepairRecheckBaseDiffMemo(
    Func<string, string, string, GitCli.GitResult>? readMergeBase = null,
    Func<string, string[], GitCli.GitResult>? readDiff = null)
{
    private readonly object _lock = new();
    private readonly Dictionary<GoalId, Entry> _entries = [];

    internal Entry ForRevisionPair(GoalId goal, string candidate, string main)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(goal, out var entry) && entry.Candidate == candidate && entry.Main == main)
                return entry;

            return _entries[goal] = new(candidate, main, readMergeBase, readDiff);
        }
    }

    internal Task WhenReady(GoalId goal)
    {
        lock (_lock)
            return _entries[goal].Completion;
    }

    internal Task WhenSelectionReady(GoalId goal)
    {
        lock (_lock)
            return _entries[goal].SelectionCompletion;
    }

    internal sealed record SelectionResult(SoloRepairRecheckScope Scope, string? RecordBatch);

    internal sealed class Entry(string candidate, string main,
        Func<string, string, string, GitCli.GitResult>? readMergeBase,
        Func<string, string[], GitCli.GitResult>? readDiff)
    {
        private readonly object _lock = new();
        private Task<SoloRepairRecheckBaseDiff>? _completion;
        private Task<SelectionResult>? _selectionCompletion;

        internal string Candidate => candidate;
        internal string Main => main;

        internal Task Completion
        {
            get
            {
                lock (_lock)
                    return _completion ?? throw new InvalidOperationException("The candidate scope read has not started.");
            }
        }

        internal Task SelectionCompletion
        {
            get
            {
                lock (_lock)
                    return _selectionCompletion ?? throw new InvalidOperationException("The candidate selection has not started.");
            }
        }

        internal SoloRepairRecheckBaseDiff Read(string root)
        {
            lock (_lock)
            {
                if (_completion is null)
                {
                    _completion = StartBackgroundRead(() => ReadBaseDiff(root));
                    return SoloRepairRecheckBaseDiff.Pending;
                }

                return _completion.IsCompleted ? _completion.GetAwaiter().GetResult() : SoloRepairRecheckBaseDiff.Pending;
            }
        }

        internal SelectionResult? ReadSelection(Func<SelectionResult> read)
        {
            lock (_lock)
            {
                if (_selectionCompletion is null)
                {
                    _selectionCompletion = StartBackgroundRead(read);
                    return null;
                }

                return _selectionCompletion.IsCompleted ? _selectionCompletion.GetAwaiter().GetResult() : null;
            }
        }

        private static Task<T> StartBackgroundRead<T>(Func<T> read)
        {
            // Keep background git launches out of the tick's ambient census window.
            using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
            return Task.Run(read);
        }

        private SoloRepairRecheckBaseDiff ReadBaseDiff(string root)
        {
            try
            {
                return SoloRepairRecheckScopeReader.ReadBaseDiff(root, candidate, main, readDiff, readMergeBase);
            }
            catch (Exception error)
            {
                return new(SoloRepairRecheckBaseDiffStatus.Faulted, Error: error.Message);
            }
        }
    }
}
