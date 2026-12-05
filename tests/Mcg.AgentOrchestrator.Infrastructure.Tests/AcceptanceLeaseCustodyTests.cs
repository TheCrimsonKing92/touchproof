using System.Buffers.Binary;
using System.Security.Cryptography;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each test owns its state database, sidecar and clock.
public sealed class AcceptanceLeaseCustodyTests : IDisposable
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mcg-lease-custody-" + Guid.NewGuid().ToString("N"));
    private readonly LeaseClock _clock = new();
    private readonly string _statePath;
    private readonly AcceptanceLeaseCoordinationStore _sidecar;

    public AcceptanceLeaseCustodyTests()
    {
        Directory.CreateDirectory(_root);
        _statePath = Path.Combine(_root, "state.db");
        _ = StateDbMigrations.EnsureUpToDate(_statePath);
        _sidecar = new AcceptanceLeaseCoordinationStore(_statePath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EachLeaseOperationLeavesStateDatabaseUnchanged(bool withAmbientWriteSession)
    {
        const string goalId = "goal";
        var store = CreateStore();
        using var observer = OpenStateDatabase();
        using var ambientConnection = withAmbientWriteSession ? OpenStateDatabase() : null;
        Execute(observer, "PRAGMA wal_checkpoint(TRUNCATE)");
        if (ambientConnection is not null)
            Execute(ambientConnection, "BEGIN IMMEDIATE");

        using (ambientConnection is null ? null : StateDbWriteSession.Enter(_statePath, ambientConnection))
        {
            Unchanged("claim", () => Assert.True(store.TryClaimAcceptanceLease(goalId, "holder", StaleAfter)));
            Unchanged("replace", () => Assert.True(store.TryReplaceAcceptanceLease(goalId, "holder", "successor")));
            var replacedAt = _clock.GetUtcNow();

            IDisposable? lease = null;
            Unchanged("acquire renewable lease", () =>
                lease = store.TryAcquireAcceptanceLease("renewable", "renewing-owner", StaleAfter));
            Assert.NotNull(lease);
            try
            {
                _clock.Advance(TimeSpan.FromMinutes(5));
                Unchanged("renew", _clock.FireRenewal);
                var renewedAt = _clock.GetUtcNow();
                Unchanged("read renewed lease", () => Assert.Equal(
                    new ReconcileAcceptanceLeaseState("renewing-owner", renewedAt, renewedAt + StaleAfter),
                    store.TryGetAcceptanceLease("renewable", StaleAfter)));
            }
            finally
            {
                Unchanged("dispose renewable lease", lease.Dispose);
            }

            var state = new ReconcileAcceptanceLeaseState("successor", replacedAt, replacedAt + StaleAfter);
            Unchanged("read holder", () => Assert.Equal(state.Owner, store.TryGetAcceptanceLeaseOwner(goalId)));
            Unchanged("read lease", () => Assert.Equal(state, store.TryGetAcceptanceLease(goalId, StaleAfter)));
            Unchanged("read lease by path", () => Assert.Equal(state,
                ReconcileSweepRemediationStore.ReadAcceptanceLease(_statePath, goalId, StaleAfter)));
            var repository = SqliteOrchestratorStateRepository.OpenReadOnly(_statePath);
            Unchanged("read lease through repository", () => Assert.Equal(state,
                repository.ReadAcceptanceLease(new GoalId(goalId), StaleAfter)));

            Unchanged("release", () => store.ReleaseAcceptanceLease(goalId, state.Owner));
            Unchanged("read released lease", () => Assert.Null(store.TryGetAcceptanceLeaseOwner(goalId)));
            Unchanged("claim across state rollback", () =>
                Assert.True(store.TryClaimAcceptanceLease(goalId, "independent", StaleAfter)));
        }

        if (ambientConnection is not null)
            Execute(ambientConnection, "ROLLBACK");
        AssertLease(store, goalId, "independent", _clock.GetUtcNow());

        void Unchanged(string operation, Action action)
        {
            var before = FingerprintStateDatabase(_statePath, observer);
            var changesBefore = ambientConnection is null ? null : Execute(ambientConnection, "SELECT total_changes()");
            action();
            var after = FingerprintStateDatabase(_statePath, observer);
            Assert.True(before == after, $"{operation} changed state.db from {before} to {after}.");
            if (ambientConnection is not null)
                Assert.Equal(changesBefore, Execute(ambientConnection, "SELECT total_changes()"));
        }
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

        Assert.True(CreateStore().TryClaimAcceptanceLease("goal", "successor", StaleAfter));

        AssertLease(store, "goal", "successor", _clock.GetUtcNow());
    }

    [Fact]
    public void V1PrefixedLeaseIsNotReclaimedByAgeAlone()
    {
        const string owner = "goal-evidence:v1:conductor:worker-build:42:held-instance";
        var store = CreateStore();
        var acquiredAt = _clock.GetUtcNow();
        Assert.True(store.TryClaimAcceptanceLease("goal", owner, StaleAfter));
        _clock.Advance(StaleAfter + TimeSpan.FromSeconds(1));

        Assert.False(CreateStore().TryClaimAcceptanceLease("goal", "contender", StaleAfter));

        AssertLease(store, "goal", owner, acquiredAt);
    }

    [Fact]
    public void ReplaceRequiresExactHolder()
    {
        var store = CreateStore();
        var acquiredAt = _clock.GetUtcNow();
        Assert.True(store.TryClaimAcceptanceLease("goal", "holder", StaleAfter));
        _clock.Advance(TimeSpan.FromMinutes(5));

        Assert.False(store.TryReplaceAcceptanceLease("goal", "Holder", "successor"));
        AssertLease(store, "goal", "holder", acquiredAt);
        Assert.True(store.TryReplaceAcceptanceLease("goal", "holder", "successor"));
        AssertLease(store, "goal", "successor", _clock.GetUtcNow());
    }

    [Fact]
    public void RenewExtendsOnlyMatchingHolder()
    {
        var store = CreateStore();
        using var lease = store.TryAcquireAcceptanceLease("goal", "original", StaleAfter);
        Assert.NotNull(lease);
        AssertLease(store, "goal", "original", _clock.GetUtcNow());

        _clock.Advance(TimeSpan.FromMinutes(5));
        _clock.FireRenewal();
        AssertLease(store, "goal", "original", _clock.GetUtcNow());

        Assert.True(store.TryReplaceAcceptanceLease("goal", "original", "successor"));
        var replacedAt = _clock.GetUtcNow();
        _clock.Advance(TimeSpan.FromMinutes(5));
        _clock.FireRenewal();
        AssertLease(store, "goal", "successor", replacedAt);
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
        Assert.Null(_sidecar.Read("goal"));
        Assert.True(store.TryClaimAcceptanceLease("goal", "other-owner", StaleAfter));
        AssertLease(store, "goal", "other-owner", acquiredAt);
    }

    private ReconcileSweepRemediationStore CreateStore() =>
        new(_statePath, busyTimeoutSeconds: 5, busyRetryDelay: null, timeProvider: _clock);

    private void AssertLease(ReconcileSweepRemediationStore store, string goalId, string owner, DateTimeOffset acquiredAt)
    {
        Assert.Equal(new ReconcileAcceptanceLeaseState(owner, acquiredAt, acquiredAt + StaleAfter),
            store.TryGetAcceptanceLease(goalId, StaleAfter));
        Assert.Equal(new AcceptanceLeaseShadowRecord(goalId, owner, acquiredAt.ToString("O")), _sidecar.Read(goalId));
        using var state = OpenStateDatabase();
        Assert.Equal(0L, Assert.IsType<long>(Execute(state, "SELECT COUNT(*) FROM reconcile_acceptance_leases")));
    }

    internal static (string ContentHash, uint ChangeCounter, string? WalHash, long DataVersion)
        FingerprintStateDatabase(string path, SqliteConnection observer)
    {
        using var file = OpenFile(path);
        var contentHash = Convert.ToHexString(SHA256.HashData(file));
        file.Position = 24; // SQLite's four-byte, big-endian file change counter.
        Span<byte> counter = stackalloc byte[sizeof(uint)];
        file.ReadExactly(counter);
        var walPath = path + "-wal";
        using var wal = File.Exists(walPath) ? OpenFile(walPath) : null;
        return (contentHash, BinaryPrimitives.ReadUInt32BigEndian(counter),
            wal is null ? null : Convert.ToHexString(SHA256.HashData(wal)),
            Assert.IsType<long>(Execute(observer, "PRAGMA data_version")));

        static FileStream OpenFile(string path) =>
            File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    private SqliteConnection OpenStateDatabase()
    {
        var connection = new SqliteConnection($"Data Source={_statePath};Mode=ReadWrite;Pooling=False");
        connection.Open();
        return connection;
    }

    private static object? Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);

    private sealed class LeaseClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private LeaseTimer? _timer;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan elapsed) => _now += elapsed;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _timer = new LeaseTimer(callback, state);

        public void FireRenewal() => Assert.IsType<LeaseTimer>(_timer).Fire();

        private sealed class LeaseTimer(TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;

            public void Fire()
            {
                Assert.False(_disposed);
                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => _disposed = true;
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
