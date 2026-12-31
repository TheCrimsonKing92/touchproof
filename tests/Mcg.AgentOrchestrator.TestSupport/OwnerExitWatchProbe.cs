using Mcg.AgentOrchestrator.Infrastructure;

internal class OwnerExitWatchProbe(bool available = true, bool exitDuringRegistration = false)
    : IOwnedRunRootProcessInspector
{
    internal List<SpawnProcessIdentity> Attempts { get; } = [];
    internal List<Subscription> Subscriptions { get; } = [];

    public OwnedRunRootOwnerInspection Inspect(SpawnProcessIdentity owner) =>
        throw new InvalidOperationException("Use the sweep's owner inspection delegate.");

    public IDisposable? WatchForExit(SpawnProcessIdentity owner, Action onExited)
    {
        Attempts.Add(owner);
        if (!available)
            return null;
        var subscription = new Subscription(owner, onExited);
        Subscriptions.Add(subscription);
        if (exitDuringRegistration)
            subscription.SignalExit();
        return subscription;
    }

    internal sealed class Subscription(SpawnProcessIdentity owner, Action onExited) : IDisposable
    {
        internal SpawnProcessIdentity Owner { get; } = owner;
        internal int Disposals { get; private set; }
        internal void SignalExit() => onExited();
        public void Dispose() => Disposals++;
    }
}
