using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class SoloRepairTestSourceScanMemo
{
    private const int Capacity = 8;
    private sealed record Entry(string Revision, SoloRepairTestSourceScan Scan);

    private readonly object _sync = new();
    private readonly Dictionary<string, Lazy<SoloRepairTestSourceScan>> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Entry> _recency = new();

    internal SoloRepairTestSourceScan Read(string revision, Func<SoloRepairTestSourceScan> scan)
    {
        if (!GitRevisionReader.IsBranchObjectId(revision)) return scan();

        Lazy<SoloRepairTestSourceScan> pending;
        lock (_sync)
        {
            if (_entries.TryGetValue(revision, out var cached))
            {
                _recency.Remove(cached);
                _recency.AddFirst(cached);
                return cached.Value.Scan;
            }

            if (!_pending.TryGetValue(revision, out pending!))
                _pending.Add(revision, pending = new(() => ScanAndRemember(revision, scan)));
        }

        return pending.Value;
    }

    private SoloRepairTestSourceScan ScanAndRemember(string revision, Func<SoloRepairTestSourceScan> scan)
    {
        try
        {
            var result = scan();
            if (result.Complete)
            {
                lock (_sync)
                {
                    _entries.Add(revision, _recency.AddFirst(new Entry(revision, result)));
                    if (_entries.Count > Capacity)
                    {
                        _entries.Remove(_recency.Last!.Value.Revision);
                        _recency.RemoveLast();
                    }
                }
            }

            return result;
        }
        finally
        {
            lock (_sync) _pending.Remove(revision);
        }
    }
}
