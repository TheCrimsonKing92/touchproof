using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its state database, sidecar and clock.
public sealed class AcceptanceLeaseCustodyTests : IDisposable
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mcg-lease-custody-" + Guid.NewGuid().ToString("N"));
    private readonly LeaseClock _clock = new();
    private readonly string _statePath;
    private readonly AcceptanceLeaseCoordinationStore _shadow;

    public AcceptanceLeaseCustodyTests()
    {
        Directory.CreateDirectory(_root);
        _statePath = Path.Combine(_root, "state.db");
        _ = StateDbMigrations.EnsureUpToDate(_statePath);
        _shadow = new AcceptanceLeaseCoordinationStore(_statePath);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task ConcurrentContendersInSeparateStoresResolveToExactlyOneHolder()
    {
        const int rounds = 20;
        var first = CreateStore();
        var second = CreateStore();
        using var start = new Barrier(participantCount: 2);

        var claims = await Task.WhenAll(Contend(first, "first"), Contend(second, "second"));

        for (var round = 0; round < rounds; round++)
        {
            Assert.NotEqual(claims[0][round], claims[1][round]);
            AssertLease(first, $"goal-{round}", claims[0][round] ? "first" : "second", _clock.GetUtcNow());
        }

        Task<bool[]> Contend(ReconcileSweepRemediationStore store, string owner) => Task.Factory.StartNew(() =>
        {
            var results = new bool[rounds];
            for (var round = 0; round < rounds; round++)
            {
                if (!start.SignalAndWait(TestHangGuard.HangSafetyBound))
                    throw new TimeoutException($"Both lease contenders did not reach the claim barrier for round {round}.");
                results[round] = store.TryClaimAcceptanceLease($"goal-{round}", owner, StaleAfter);
            }
            return results;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    [Fact]
    public void StaleLeaseIsReclaimedByNewOwner()
    {
        var store = CreateStore();
        var oldTime = _clock.GetUtcNow();
        Assert.True(store.TryClaimAcceptanceLease("goal", "legacy-owner", StaleAfter));
        AssertLease(store, "goal", "legacy-owner", oldTime);
        _clock.Advance(StaleAfter + TimeSpan.FromSeconds(1));

        Assert.True(store.TryClaimAcceptanceLease("goal", "successor", StaleAfter));

        AssertLease(store, "goal", "successor", _clock.GetUtcNow());
    }

    [Fact]
    public void FreshLeaseIsRefused()
    {
        var store = CreateStore();
        var acquiredAt = _clock.GetUtcNow();
        Assert.True(store.TryClaimAcceptanceLease("goal", "legacy-owner", StaleAfter));
        AssertLease(store, "goal", "legacy-owner", acquiredAt);
        _clock.Advance(StaleAfter - TimeSpan.FromSeconds(1));

        Assert.False(store.TryClaimAcceptanceLease("goal", "contender", StaleAfter));

        AssertLease(store, "goal", "legacy-owner", acquiredAt);
    }

    [Fact]
    public void NonOwnerReleaseKeepsLeaseAndOwnerReleaseFreesIt()
    {
        var store = CreateStore();
        var acquiredAt = _clock.GetUtcNow();
        Assert.True(store.TryClaimAcceptanceLease("goal", "holder", StaleAfter));
        AssertLease(store, "goal", "holder", acquiredAt);

        store.ReleaseAcceptanceLease("goal", "other-owner");
        AssertLease(store, "goal", "holder", acquiredAt);

        store.ReleaseAcceptanceLease("goal", "holder");
        Assert.Null(store.TryGetAcceptanceLease("goal", StaleAfter));
        Assert.Null(_shadow.Read("goal"));
        Assert.True(store.TryClaimAcceptanceLease("goal", "other-owner", StaleAfter));
        AssertLease(store, "goal", "other-owner", acquiredAt);
    }

    private ReconcileSweepRemediationStore CreateStore() =>
        new(_statePath, busyTimeoutSeconds: 5, busyRetryDelay: null, timeProvider: _clock);

    private void AssertLease(ReconcileSweepRemediationStore store, string goalId, string owner, DateTimeOffset acquiredAt)
    {
        Assert.Equal(new ReconcileAcceptanceLeaseState(owner, acquiredAt, acquiredAt + StaleAfter),
            store.TryGetAcceptanceLease(goalId, StaleAfter));
        Assert.Equal(new AcceptanceLeaseShadowRecord(goalId, owner, acquiredAt.ToString("O")), _shadow.Read(goalId));
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);

    private sealed class LeaseClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }
}
