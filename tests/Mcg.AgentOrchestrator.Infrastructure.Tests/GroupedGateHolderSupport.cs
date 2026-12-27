using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class GroupedGateHolderSupport
{
    internal sealed class DurableHolderFixture : IDisposable
    {
        private readonly IDisposable _claim;
        internal List<string> Events { get; } = [];
        internal AcceptanceHolderLease Lease { get; }
        internal ConductorGroupedGateAttemptCoordinator Coordinator { get; }
        internal ConductorGroupedGateAttempt Attempt { get; }
        internal AcceptanceHolderBinding Binding => AcceptanceHolderBinding.For(Attempt);

        internal DurableHolderFixture(string root, string kind)
        {
            var holder = new SpawnProcessIdentity(222, DateTimeOffset.UnixEpoch, "C:\\dotnet.exe");
            var generation = new SpawnProcessIdentity(111, DateTimeOffset.UnixEpoch, "C:\\dotnet.exe");
            Lease = new AcceptanceHolderLease(utcNow: () => DateTimeOffset.UnixEpoch,
                classify: _ => SpawnTrackedProcessStatus.LiveMatch,
                attach: _ => new EmptyContainment(),
                job: (_, identity, status, _) =>
                {
                    Assert.Equal(holder, identity);
                    return new(status == SpawnTrackedProcessStatus.LiveMatch,
                        status == SpawnTrackedProcessStatus.DeadOrRecycled, "test-holder");
                }, eventSink: Events.Add);
            Coordinator = new ConductorGroupedGateAttemptCoordinator(root,
                generationId: 111, isProcessAlive: pid => pid == 222,
                classifyHolder: _ => SpawnTrackedProcessStatus.LiveMatch,
                holderLease: Lease, generationIdentity: generation, eventSink: Events.Add,
                utcNow: () => DateTimeOffset.UnixEpoch);
            Attempt = GroupedGateSupport.SaveAttempt(Coordinator, root, kind);
            Assert.Equal(1, Attempt.HolderContractVersion);
            Lease.Reserve(Binding, generation);
            _claim = Lease.Claim(Binding, holder);
            Assert.Equal(holder, Lease.Read(Binding).Holder);
        }

        public void Dispose() => _claim.Dispose();
    }

    private sealed class EmptyContainment : IDisposable
    {
        public void Dispose() { }
    }
}
