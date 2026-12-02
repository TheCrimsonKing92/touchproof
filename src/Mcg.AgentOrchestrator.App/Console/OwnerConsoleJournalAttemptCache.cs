using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed class OwnerConsoleJournalAttemptCache
{
    private const int Capacity = 64;
    private readonly string _executionDirectory;
    private readonly Func<string, GoalId, IReadOnlyList<GoalOperationJournalEntry>> _read;
    private readonly object _gate = new();
    private readonly Dictionary<GoalId, LinkedListNode<Entry>> _entries = new();
    private readonly LinkedList<Entry> _recency = new();

    internal OwnerConsoleJournalAttemptCache(string executionDirectory,
        Func<string, GoalId, IReadOnlyList<GoalOperationJournalEntry>>? read = null)
    {
        _executionDirectory = executionDirectory;
        _read = read ?? ((directory, goalId) => GoalOperationJournal.Read(directory, goalId).Entries);
    }

    internal int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    internal IReadOnlyList<GoalOperationJournalEntry> Attempts(GoalId goalId)
    {
        lock (_gate)
        {
            var path = GoalOperationJournal.PathFor(_executionDirectory, goalId);
            var stamp = new JournalStamp(FileStamp.Capture(path), FileStamp.Capture(path + ".gz"),
                FileStamp.Capture(GoalOperationJournal.ArchivePathFor(_executionDirectory, goalId)));

            if (_entries.TryGetValue(goalId, out var cached))
            {
                _recency.Remove(cached);
                if (cached.Value.Stamp == stamp)
                {
                    _recency.AddFirst(cached);
                    return cached.Value.Attempts;
                }

                _entries.Remove(goalId);
            }

            // Keep the pre-read stamp so an append during the read invalidates the next lookup.
            var attempts = _read(_executionDirectory, goalId);
            _entries.Add(goalId, _recency.AddFirst(new Entry(goalId, stamp, attempts)));
            if (_entries.Count > Capacity)
            {
                _entries.Remove(_recency.Last!.Value.GoalId);
                _recency.RemoveLast();
            }

            return attempts;
        }
    }

    private sealed record Entry(GoalId GoalId, JournalStamp Stamp, IReadOnlyList<GoalOperationJournalEntry> Attempts);

    private readonly record struct JournalStamp(FileStamp Plain, FileStamp Compressed, FileStamp Archive);

    private readonly record struct FileStamp(bool Exists, long Length, DateTime LastWriteUtc, DateTime CreationUtc)
    {
        internal static FileStamp Capture(string path)
        {
            var file = new FileInfo(path);
            return file.Exists ? new FileStamp(true, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc) : default;
        }
    }
}
