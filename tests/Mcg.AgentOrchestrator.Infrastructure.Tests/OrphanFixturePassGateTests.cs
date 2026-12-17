using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class OrphanFixturePassGateTests
{
    private static readonly TimeSpan Cadence = TimeSpan.FromMinutes(5);

    [Fact]
    public void FirstPassAndCadenceBoundaryAreDue()
    {
        var clock = new GateClock();
        var gate = new OrphanFixturePassGate(clock, Cadence);

        Assert.True(gate.TryBeginPass());
        clock.Advance(Cadence - TimeSpan.FromTicks(1));
        Assert.False(gate.TryBeginPass());
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.True(gate.TryBeginPass());
        Assert.False(gate.TryBeginPass());
    }

    [Fact]
    public void ResetMakesTheNextPassDue()
    {
        var gate = new OrphanFixturePassGate(new GateClock(), Cadence);
        Assert.True(gate.TryBeginPass());
        Assert.False(gate.TryBeginPass());

        gate.Reset();

        Assert.True(gate.TryBeginPass());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveCadenceIsRejected(int seconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>("cadence",
            () => new OrphanFixturePassGate(new GateClock(), TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public async Task ConcurrentCallersAdmitOnePassPerInterval()
    {
        var clock = new GateClock();
        var gate = new OrphanFixturePassGate(clock, Cadence);
        Assert.True(gate.TryBeginPass());
        clock.Advance(Cadence);

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callers = Enumerable.Range(0, 8).Select(async _ =>
        {
            await start.Task;
            return gate.TryBeginPass();
        }).ToArray();
        start.SetResult();

        Assert.Single(await Task.WhenAll(callers), admitted => admitted);
    }

    [Fact]
    public void OwnedRootSweepUsesAFiveMinuteCadence()
    {
        Assert.Equal(Cadence, new TerminalGoalSweep.OwnedRootSweepState().OrphanFixtureGate.Cadence);
    }

    [Fact]
    public void SweepSkipsDiscoveryAndSnapshotInsideCadenceAndReturnsDueEvents()
    {
        using var fixture = new SweepFixture();
        var first = fixture.Sweep();
        Assert.Equal(1, fixture.DiscoveryReads);
        Assert.Equal(1, fixture.SnapshotReads);
        Assert.Same(fixture.PassEvents, first.Events);
        Assert.Equal(
            "SWEEP_ORPHAN_FIXTURE_REFUSED pid=27068 name=pwsh.exe evidence=p69bc reason=inspection-unavailable",
            Assert.Single(first.Events));

        fixture.Clock.Advance(Cadence - TimeSpan.FromSeconds(1));
        var skipped = fixture.Sweep();
        Assert.Equal(1, fixture.DiscoveryReads);
        Assert.Equal(1, fixture.SnapshotReads);
        Assert.Empty(skipped.Events);
        Assert.Contains("owned-root-orphan-fixtures:0:1", skipped.Timing.Split(','));

        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        var due = fixture.Sweep();
        Assert.Equal(2, fixture.DiscoveryReads);
        Assert.Equal(2, fixture.SnapshotReads);
        Assert.Same(fixture.PassEvents, due.Events);
        Assert.Equal(first.Events, due.Events);
    }

    [Fact]
    public void ConductorStartupMakesTheSweepDueInsideCadence()
    {
        using var fixture = new SweepFixture();
        Assert.Single(fixture.Sweep().Events);
        Assert.Equal(1, fixture.DiscoveryReads);

        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Single(fixture.Sweep(beginConductorStartup: true).Events);
        Assert.Equal(2, fixture.DiscoveryReads);
        Assert.Equal(2, fixture.SnapshotReads);

        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(fixture.Sweep().Events);
        Assert.Equal(2, fixture.DiscoveryReads);
        Assert.Equal(2, fixture.SnapshotReads);
    }

    private sealed class GateClock : TimeProvider
    {
        private TimeSpan _elapsed;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + _elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsed.Ticks;

        internal void Advance(TimeSpan amount) => _elapsed += amount;
    }

    private sealed class SweepFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mcg-orphan-cadence-");
        private readonly CountingSources _sharedStore;
        private readonly TerminalGoalSweep.OwnedRootSweepState _state;

        internal SweepFixture()
        {
            _sharedStore = new CountingSources(Path.Combine(_root.FullName, "shared-fixtures"), Clock.GetUtcNow());
            _state = new()
            {
                OrphanFixtureGate = new(Clock, Cadence),
                OrphanFixturePass = RunPass
            };
        }

        internal GateClock Clock { get; } = new();
        internal int DiscoveryReads { get; private set; }
        internal int SnapshotReads => _sharedStore.SnapshotReads;
        internal IReadOnlyList<string> PassEvents { get; private set; } = [];
        private string StateDbPath => Path.Combine(_root.FullName, "unused.db");

        internal (IReadOnlyList<string> Events, string Timing) Sweep(bool beginConductorStartup = false)
        {
            var ledger = new ConductorTickStepLedger(() => TimeSpan.Zero);
            using var activation = ledger.Activate();
            ledger.EnterPhase("sweep");
            var result = TerminalGoalSweep.ReapOwnedBuildRoots(
                StateDbPath, reclaimGoalRoots: false,
                tempRoot: Path.Combine(_root.FullName, "temp"), clock: Clock, sweepState: _state,
                storageRoot: new DotnetBuildStorageRoot(Path.Combine(_root.FullName, "build-storage")),
                orchestratorTempParent: Path.Combine(_root.FullName, "orchestrator-temp"),
                beginConductorStartup: beginConductorStartup);
            Assert.NotNull(result.OrphanFixtureEvents);
            return (result.OrphanFixtureEvents, ledger.FormatPhaseSteps("sweep", ["owned-root-orphan-fixtures"]));
        }

        private IReadOnlyList<string> RunPass(string stateDbPath)
        {
            var store = DiscoverSharedStore(stateDbPath);
            PassEvents = new OrphanFixtureReaper(store, Clock).RunPass();
            return PassEvents;
        }

        private CountingSources DiscoverSharedStore(string stateDbPath)
        {
            Assert.Equal(StateDbPath, stateDbPath);
            DiscoveryReads++;
            return _sharedStore;
        }

        public void Dispose() => _root.Delete(recursive: true);
    }

    private sealed class CountingSources(string testRoot, DateTimeOffset now) : IOrphanFixtureReaperSources
    {
        private const int OrphanPid = 27068;
        private readonly ProcessInspectionRecord _orphan = new(OrphanPid, 999, "pwsh.exe",
            @"C:\Windows\System32\pwsh.exe", now.AddMinutes(-16),
            "pwsh.exe -NoProfile -Command fixture", ProcessInspectionStatus.Available);

        internal int SnapshotReads { get; private set; }
        public string? ReadPolicyJson() => null;
        public IReadOnlyList<string> SharedTestRoots => [testRoot];
        public IReadOnlyList<string> EvidenceRoots => [];

        public IReadOnlyDictionary<int, ProcessInspectionRecord> ReadSnapshot()
        {
            SnapshotReads++;
            return new Dictionary<int, ProcessInspectionRecord> { [OrphanPid] = _orphan };
        }

        public IReadOnlyList<OwnedFixtureRoot> ListOwnedRoots()
        {
            var key = $"p{OrphanPid:x}";
            return [new(OrphanPid, key, Path.Combine(testRoot, key), now.AddMinutes(-16).AddSeconds(1))];
        }

        public IReadOnlyCollection<int> ReadConductorPids() => [];
        public IReadOnlyCollection<int> ReadSupervisorPids() => [];
        public IReadOnlyCollection<int> ReadRegisteredPids() => [];
        public IReadOnlyCollection<int> ReadLineagePids(IReadOnlyDictionary<int, ProcessInspectionRecord> snapshot) => [];
        public ProcessInspectionRecord? ReadCurrent(int processId) => null;
        public bool TryStopTree(int processId) => false;
    }
}
