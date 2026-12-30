using System.Collections.Concurrent;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Serialize delivery checks and appends across writers. GoalEventsJournal.Append owns the cursor.
internal static class GoalEventCursorRegistry
{
    private static readonly ConcurrentDictionary<string, object> Locks = new(StringComparer.OrdinalIgnoreCase);

    internal static object LockFor(string path) =>
        Locks.GetOrAdd(Path.GetFullPath(path), static _ => new object());
}
