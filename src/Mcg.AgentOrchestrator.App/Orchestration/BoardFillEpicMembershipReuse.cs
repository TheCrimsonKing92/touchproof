using System.Collections.Frozen;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class BoardFillEpicMembershipReuse(
    string storePath, Func<IReadOnlyList<BacklogItem>, IReadOnlySet<string>> read, Func<DateTime>? utcNow = null)
{
    private readonly object _gate = new();
    private readonly string _walPath = storePath + "-wal";
    private Entry? _entry;

    internal IReadOnlySet<string> Read(IReadOnlyList<BacklogItem> items)
    {
        lock (_gate)
        {
            var stamp = TrySample();
            var ids = items.Select(item => item.Id);
            if (_entry is { } previous && previous.Stamp == stamp && previous.Ids.SetEquals(ids))
                return previous.Members;

            _entry = null;
            var requestedIds = ids.ToHashSet(StringComparer.Ordinal);
            var members = read(items);
            if (stamp is not { } sampled) return members;

            var snapshot = members.ToFrozenSet(StringComparer.Ordinal);
            // A write during the query must invalidate this entry on the next read.
            _entry = new(requestedIds, sampled, snapshot);
            return snapshot;
        }
    }

    private StoreStamp? TrySample()
    {
        // A recent write can share a filesystem timestamp with the next write.
        var latestSafeWrite = (utcNow?.Invoke() ?? DateTime.UtcNow).AddSeconds(-2);
        try
        {
            var main = FileStamp.Read(storePath);
            var wal = ReadWalStamp();
            if (main.LastWriteUtc > latestSafeWrite || wal?.LastWriteUtc > latestSafeWrite)
                return null;
            return new StoreStamp(main, wal);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private FileStamp? ReadWalStamp()
    {
        // File.Exists also returns false on access errors. Only a missing WAL is a valid stamp.
        try { _ = File.GetAttributes(_walPath); }
        catch (FileNotFoundException) { return null; }
        return FileStamp.Read(_walPath);
    }

    private readonly record struct FileStamp(long Length, DateTime LastWriteUtc)
    {
        internal static FileStamp Read(string path)
        {
            var file = new FileInfo(path);
            return new(file.Length, file.LastWriteTimeUtc);
        }
    }

    private readonly record struct StoreStamp(FileStamp Main, FileStamp? Wal);
    private sealed record Entry(HashSet<string> Ids, StoreStamp Stamp, FrozenSet<string> Members);
}
