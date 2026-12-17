using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class OwnerExitWatchSet(IOwnedRunRootProcessInspector? watcher) : IDisposable
{
    // The sweep gate serializes access to the dictionary. Callbacks only update
    // their entry's exit state and this set's version.
    private readonly Dictionary<(int Pid, DateTimeOffset Start), Entry> _entries = [];
    private long _version;

    internal long Version => Volatile.Read(ref _version);

    internal bool IsQuiet((int Pid, DateTimeOffset Start) owner) =>
        _entries.TryGetValue(owner, out var entry) && entry.Subscription is not null && entry.IsQuiet;

    internal void Admit((int Pid, DateTimeOffset Start) owner)
    {
        if (watcher is null || owner.Pid <= 0 || owner.Start == default || _entries.ContainsKey(owner))
            return;

        var entry = new Entry(this);
        _entries.Add(owner, entry);
        entry.Subscription = watcher.WatchForExit(new(owner.Pid, owner.Start, string.Empty), entry.SignalExit);
    }

    public void Dispose()
    {
        foreach (var entry in _entries.Values)
            entry.Dispose();
        _entries.Clear();
    }

    private sealed class Entry(OwnerExitWatchSet set) : IDisposable
    {
        private int _state;
        internal IDisposable? Subscription { get; set; }
        internal bool IsQuiet => Volatile.Read(ref _state) == 0;

        internal void SignalExit()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) == 0)
                Interlocked.Increment(ref set._version);
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _state, 2);
            Subscription?.Dispose();
        }
    }
}
