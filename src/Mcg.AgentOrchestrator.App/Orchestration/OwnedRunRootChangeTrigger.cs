using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class OwnedRunRootChangeTrigger : IDisposable
{
    private readonly Dictionary<SpawnProcessIdentity, OwnerWatch> _watches = [];
    private readonly HashSet<SpawnProcessIdentity> _ownersSeenInCycle = [];
    private string? _registeredRevision;
    private string? _cycleRevision;
    private string? _lastPageRevision;
    private long _reapCursor;
    private long _ownerExitVersion;
    private long _acknowledgedOwnerExitVersion;
    private bool _observedRunsDirectory;
    private DateTimeOffset? _runsLastWrite;
    private int _observationCursor;

    internal DateTimeOffset RetryAcknowledgedThrough { get; private set; } = DateTimeOffset.MinValue;
    internal long OwnerExitVersion => Volatile.Read(ref _ownerExitVersion);

    internal bool RegisteredWorkDue(OwnedRunRootRegistrySnapshot registry, DateTimeOffset now, long ownerExitVersion) =>
        _reapCursor != 0 || _registeredRevision != registry.Revision ||
        _acknowledgedOwnerExitVersion != ownerExitVersion || registry.NextRetry <= now;

    internal long RegisteredCursor(OwnedRunRootRegistrySnapshot registry, long ownerExitVersion)
    {
        if (_acknowledgedOwnerExitVersion != ownerExitVersion || _lastPageRevision is null)
            return 0;

        // A scan that covered only the tail still has a revision for locating the next change.
        return registry.RewindCursor(_reapCursor, _lastPageRevision);
    }

    internal void AcknowledgeRegistered(
        string revision, DateTimeOffset now, long ownerExitVersion, long cursor, long nextCursor,
        OwnerInspectionRecorder inspections)
    {
        if (cursor == 0 || _reapCursor == 0)
        {
            // A scan starting at a changed row covers only the tail. Keep earlier
            // owners watched until a scan from the beginning can account for them.
            _cycleRevision = cursor == 0 ? revision : null;
            _ownersSeenInCycle.Clear();
        }
        _ownersSeenInCycle.UnionWith(inspections.SeenOwners);

        foreach (var (owner, watch) in _watches.ToArray())
        {
            if (watch.Ended || (nextCursor == 0 && _cycleRevision is not null && !_ownersSeenInCycle.Contains(owner)))
            {
                watch.Dispose();
                _watches.Remove(owner);
            }
        }
        foreach (var owner in inspections.SeenOwners)
        {
            if (!_watches.ContainsKey(owner))
            {
                var watch = new OwnerWatch(() => Interlocked.Increment(ref _ownerExitVersion));
                watch.Subscription = inspections.Inspector.WatchForExit(owner, watch.SignalExit);
                if (watch.Subscription is not null)
                    _watches.Add(owner, watch);
            }
        }

        _lastPageRevision = revision;
        _acknowledgedOwnerExitVersion = ownerExitVersion;
        _reapCursor = nextCursor;
        if (nextCursor == 0)
        {
            // A page can miss a change made behind its cursor. Acknowledge the
            // revision sampled before the first page, so that change stays due.
            _registeredRevision = _cycleRevision;
            RetryAcknowledgedThrough = now;
        }
    }

    internal bool ObservationDue(DateTimeOffset? lastWrite) =>
        !_observedRunsDirectory || _runsLastWrite != lastWrite || _observationCursor != 0;

    internal int ObservationCursor(DateTimeOffset? lastWrite) =>
        _runsLastWrite == lastWrite ? _observationCursor : 0;

    internal void AcknowledgeObservation(DateTimeOffset? lastWrite, int nextCursor)
    {
        _runsLastWrite = lastWrite;
        _observationCursor = nextCursor;
        _observedRunsDirectory = nextCursor == 0;
    }

    public void Dispose()
    {
        foreach (var watch in _watches.Values)
            watch.Dispose();
        _watches.Clear();
    }

    internal sealed class OwnerInspectionRecorder(IOwnedRunRootProcessInspector inspector) : IOwnedRunRootProcessInspector
    {
        internal IOwnedRunRootProcessInspector Inspector => inspector;
        internal HashSet<SpawnProcessIdentity> SeenOwners { get; } = [];

        public OwnedRunRootOwnerInspection Inspect(SpawnProcessIdentity recordedOwner)
        {
            var inspection = inspector.Inspect(recordedOwner);
            var observedOwner = inspection.Liveness == OwnedRunRootOwnerLiveness.Live
                ? recordedOwner
                : inspection.ObservedOwner;
            if (observedOwner is not null)
                SeenOwners.Add(observedOwner);
            return inspection;
        }
    }

    private sealed class OwnerWatch(Action onExit) : IDisposable
    {
        // Event delivery can race with the sweep disposing the subscription.
        private int _state;
        internal IDisposable? Subscription { get; set; }
        internal bool Ended => Volatile.Read(ref _state) == 1;

        internal void SignalExit()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) == 0)
                onExit();
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _state, 2);
            Subscription?.Dispose();
        }
    }
}
