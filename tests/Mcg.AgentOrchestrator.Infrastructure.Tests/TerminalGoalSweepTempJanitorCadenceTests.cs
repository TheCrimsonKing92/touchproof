using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Each test uses its own sweep state, clock, and filesystem roots.
public sealed class TerminalGoalSweepTempJanitorCadenceTests : IDisposable
{
    private readonly DirectoryInfo fixtureRoot = Directory.CreateTempSubdirectory("owned-root-janitor-");
    private readonly SweepClock clock = new(DateTimeOffset.UtcNow.AddDays(2));
    private readonly TerminalGoalSweep.OwnedRootSweepState sweepState = new();
    private readonly Dictionary<TempArtifactOwner, TerminalBuildRootOwnerLiveness> owners = [];
    private readonly List<string> enumerated = [];

    [Fact]
    public void QuietTicksDoNotEnumerateTempAndEndedOwnerReapsOnlyItsPaths()
    {
        var ended = new TempArtifactOwner(101, clock.GetUtcNow());
        var live = new TempArtifactOwner(102, clock.GetUtcNow());
        owners[ended] = TerminalBuildRootOwnerLiveness.Live;
        owners[live] = TerminalBuildRootOwnerLiveness.Live;
        var capture = SeedFile(CaptureName(), TimeSpan.FromMinutes(5));
        var digest = SeedDigest(TimeSpan.FromMinutes(5));
        var protectedCapture = SeedFile(CaptureName(), TimeSpan.FromHours(3));
        var unrecorded = SeedFile(CaptureName(), TimeSpan.FromHours(3));
        Ledger.RecordCreated(TempArtifactKind.Capture, capture, ended);
        Ledger.RecordCreated(TempArtifactKind.Digest, digest, ended);
        Ledger.RecordCreated(TempArtifactKind.Capture, protectedCapture, live);

        Assert.Contains("trigger=none entries_enumerated=0", Observation(RunTick().Events));
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Contains("trigger=none entries_enumerated=0", Observation(RunTick().Events));
        Assert.Empty(enumerated);
        Assert.True(File.Exists(capture));
        Assert.True(Directory.Exists(digest));
        Assert.True(File.Exists(unrecorded));

        owners[ended] = TerminalBuildRootOwnerLiveness.Gone;
        var next = RunTick();

        Assert.Contains(",owned-root-temp-janitor:0:1,", next.SweepTiming);
        Assert.Contains("trigger=owner-ended records_removed=2", Observation(next.Events));
        Assert.Contains("removed_files=1 removed_folders=1", Observation(next.Events));
        Assert.Empty(enumerated);
        Assert.False(File.Exists(capture));
        Assert.False(Directory.Exists(digest));
        Assert.True(File.Exists(protectedCapture));
        Assert.True(File.Exists(unrecorded));
        Assert.Equal(new[] { live }, Ledger.ReadOwners(FailOnDiagnostic));
    }

    [Fact]
    public void StartupRecordsUnknownArtifactsOnceAndReapsOnlyEligiblePaths()
    {
        var oldCapture = SeedFile(CaptureName(), TimeSpan.FromHours(3));
        var oldDigest = SeedDigest(TimeSpan.FromHours(3));
        var fresh = SeedFile(CaptureName(), TimeSpan.FromMinutes(5));
        var unrelated = SeedFile("unrelated.out", TimeSpan.FromHours(3));
        var dead = new TempArtifactOwner(103, clock.GetUtcNow());
        owners[dead] = TerminalBuildRootOwnerLiveness.Mismatched;
        var recorded = SeedFile(CaptureName(), TimeSpan.FromMinutes(5));
        Ledger.RecordCreated(TempArtifactKind.Capture, recorded, dead);

        // First live conductor sweep requests build-root reclamation, without the explicit startup flag.
        var first = RunTick(reclaimGoalRoots: true);
        Assert.Equal("SWEEP_TEMP_ARTIFACT_STARTUP unknown_count=3", StartupEvent(first.Events));
        Assert.Contains("removed_files=2 removed_folders=1", Observation(first.Events));
        Assert.Contains("trigger=startup records_removed=3", Observation(first.Events));
        Assert.Contains(TempRoot, enumerated);
        Assert.False(File.Exists(oldCapture));
        Assert.False(Directory.Exists(oldDigest));
        Assert.False(File.Exists(recorded));
        Assert.True(File.Exists(unrelated));
        Assert.True(File.Exists(fresh));
        var unknown = Assert.Single(Ledger.ReadRecords(null, FailOnDiagnostic));
        Assert.NotNull(unknown);
        Assert.Null(unknown.Owner);
        Assert.Equal(TempArtifactKind.Capture, unknown.Kind);
        Assert.Equal(fresh, unknown.Path);
        Assert.Equal(File.GetLastWriteTimeUtc(fresh), unknown.LastWriteTimeUtc);
        Assert.Equal(File.GetCreationTimeUtc(fresh), unknown.CreationTimeUtc);

        enumerated.Clear();
        var quiet = RunTick(reclaimGoalRoots: true);
        Assert.DoesNotContain(quiet.Events, IsStartupEvent);
        Assert.Empty(enumerated);

        var restarted = RunTick(beginConductorStartup: true);
        Assert.Equal("SWEEP_TEMP_ARTIFACT_STARTUP unknown_count=0", StartupEvent(restarted.Events));
        Assert.Contains("removed_files=0 removed_folders=0", Observation(restarted.Events));
        Assert.True(File.Exists(fresh));

        clock.Advance(TimeSpan.FromHours(1));
        var laterRestart = RunTick(beginConductorStartup: true);
        Assert.Equal("SWEEP_TEMP_ARTIFACT_STARTUP unknown_count=0", StartupEvent(laterRestart.Events));
        Assert.Contains("removed_files=1 removed_folders=0", Observation(laterRestart.Events));
        Assert.False(File.Exists(fresh));
        Assert.Empty(Ledger.ReadRecords(null, FailOnDiagnostic));
    }

    [Fact]
    public void InconclusiveOwnerIsRetainedAndInvalidLedgerTargetsAreNeverDeleted()
    {
        var owner = new TempArtifactOwner(104, clock.GetUtcNow());
        owners[owner] = TerminalBuildRootOwnerLiveness.Unknown;
        var capture = SeedFile(CaptureName(), TimeSpan.FromHours(3));
        var outside = Path.Combine(fixtureRoot.FullName, CaptureName());
        File.WriteAllText(outside, "outside");
        var wrongType = Path.Combine(TempRoot, CaptureName());
        Directory.CreateDirectory(wrongType);
        Ledger.RecordCreated(TempArtifactKind.Capture, capture, owner);
        Ledger.RecordCreated(TempArtifactKind.Capture, outside, owner);
        Ledger.RecordCreated(TempArtifactKind.Capture, wrongType, owner);

        Assert.Contains("trigger=none entries_enumerated=0", Observation(RunTick().Events));
        Assert.True(File.Exists(capture));

        owners[owner] = TerminalBuildRootOwnerLiveness.Gone;
        var next = RunTick();

        Assert.False(File.Exists(capture));
        Assert.True(File.Exists(outside));
        Assert.True(Directory.Exists(wrongType));
        Assert.Empty(enumerated);
        Assert.Contains(next.Events, line => line.Contains("outside the temp locations", StringComparison.Ordinal));
        Assert.Contains(next.Events, line => line.Contains("on-disk type", StringComparison.Ordinal));
        Assert.Equal(2, Ledger.ReadRecords(owner, FailOnDiagnostic).Count());
        Assert.Contains("trigger=none entries_enumerated=0", Observation(RunTick().Events));
    }

    private (string SweepTiming, IReadOnlyList<string> Events) RunTick(
        bool reclaimGoalRoots = false, bool beginConductorStartup = false)
    {
        var kernel = new AgentOrchestratorKernel();
        GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, AgentCatalog.Default().Agents, "Owned-root sweep fixture");
        TerminalGoalSweepOwnedRootResult? ownedRoots = null;
        var loop = new ConductorBatchLoop(measuredSweep: _ =>
        {
            ownedRoots = ConductorTickStepLedger.Measure("owned-root-reap", () => TerminalGoalSweep.ReapOwnedBuildRoots(
                Path.Combine(fixtureRoot.FullName, "unused.db"),
                reclaimGoalRoots: reclaimGoalRoots,
                tempRoot: TempRoot,
                clock: clock,
                sweepState: sweepState,
                storageRoot: new DotnetBuildStorageRoot(Path.Combine(fixtureRoot.FullName, "build-storage")),
                orchestratorTempParent: OrchestratorTempParent,
                inspectGoalOwner: (pid, start) =>
                {
                    Assert.NotNull(start);
                    return new(owners[new(pid, start.Value)], "fixture");
                },
                beginConductorStartup: beginConductorStartup));
            return new TerminalGoalSweepResult([]) { OwnedRoots = ownedRoots };
        }, processCpuTime: () => TimeSpan.Zero);

        var previousObserver = TempRootJanitor.TempLocationEnumerated.Value;
        try
        {
            TempRootJanitor.TempLocationEnumerated.Value = enumerated.Add;
            var tick = ConductorBatchLoopTestsStepLedger.OneTick(loop, kernel, ConductorBatchLoopTestsStepLedger.FixtureDriver());
            Assert.NotNull(ownedRoots);
            return (ConductorBatchLoopTestsStepLedger.Phase(tick, "sweep"), ownedRoots.OperatorEvents);
        }
        finally { TempRootJanitor.TempLocationEnumerated.Value = previousObserver; }
    }

    private string TempRoot => Path.Combine(fixtureRoot.FullName, "temp");
    private string OrchestratorTempParent => Path.Combine(fixtureRoot.FullName, "orchestrator-temp");
    private TempArtifactOwnerLedger Ledger => new(OrchestratorTempParent);

    private string SeedFile(string name, TimeSpan age)
    {
        Directory.CreateDirectory(TempRoot);
        var path = Path.Combine(TempRoot, name);
        File.WriteAllText(path, "log");
        var written = (clock.GetUtcNow() - age).UtcDateTime;
        File.SetCreationTimeUtc(path, written);
        File.SetLastWriteTimeUtc(path, written);
        return path;
    }

    private string SeedDigest(TimeSpan age)
    {
        var path = Path.Combine(TempRoot, $"mcg-worktree-digest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        var written = (clock.GetUtcNow() - age).UtcDateTime;
        Directory.SetCreationTimeUtc(path, written);
        Directory.SetLastWriteTimeUtc(path, written);
        return path;
    }

    private static string Observation(IReadOnlyList<string> events) =>
        Assert.Single(events, line => line.StartsWith("SWEEP_OWNED_ROOT_OBSERVED detail=\"owned-root-reap ", StringComparison.Ordinal));

    private static string StartupEvent(IReadOnlyList<string> events) => Assert.Single(events, IsStartupEvent);

    private static bool IsStartupEvent(string line) =>
        line.StartsWith("SWEEP_TEMP_ARTIFACT_STARTUP ", StringComparison.Ordinal);

    private static string CaptureName() => $"mcg-acc-{Guid.NewGuid():N}.out";
    private static void FailOnDiagnostic(string diagnostic) => Assert.Fail(diagnostic);

    public void Dispose() => fixtureRoot.Delete(recursive: true);

    private sealed class SweepClock(DateTimeOffset start) : TimeProvider
    {
        private TimeSpan elapsed;

        public override DateTimeOffset GetUtcNow() => start + elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => elapsed.Ticks;

        internal void Advance(TimeSpan amount) => elapsed += amount;
    }
}
