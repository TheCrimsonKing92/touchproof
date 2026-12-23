using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class UnstoredGoalBuildRootSweepWiringTests : IDisposable
{
    private const int LivePid = 101;
    private const int ExitedPid = 102;
    private const int RetentionDays = 7;
    private const int PayloadBytes = 2938;
    private const string ReclaimedEventPrefix = "SWEEP_UNSTORED_BUILD_ROOT_RECLAIMED ";
    private static readonly DateTimeOffset Now = new(2026, 1, 31, 0, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Payload = Enumerable.Repeat((byte)0x4a, PayloadBytes).ToArray();

    private readonly string _temp = Directory.CreateTempSubdirectory("unstored-sweep-wiring-").FullName;
    private readonly TerminalGoalSweep.OwnedRootSweepState _state;
    private readonly OrchestratorProjectRegistry _projects;
    private readonly GoalId _anchor = GoalBuildRootFixture.Id(1);
    private GoalStatus _anchorStatus = GoalStatus.Active;
    private string Repo => Path.Combine(_temp, "repo");
    private string Db => Path.Combine(Repo, ".orchestrator", "state.db");
    private DotnetBuildStorageRoot Storage => new(Path.Combine(_temp, "isolated"));
    private string GoalsFolder => Path.Combine(Storage.RootPath, "goals");
    private string ReclaimFolder => Path.Combine(Storage.RootPath, "goal-root-reclaim");

    public UnstoredGoalBuildRootSweepWiringTests()
    {
        StateDbMigrations.EnsureUpToDate(Db);
        _projects = new(Path.Combine(_temp, "registry"), Path.Combine(_temp, "data"));
        // Isolate the registered-run reaper while leaving the real registry visible to retention.
        var runRootDb = Path.Combine(_temp, "run-roots.db");
        StateDbMigrations.EnsureUpToDate(runRootDb);
        _state = new() { RunRootStoreFactory = _ => new OwnedRunRootRegistry(runRootDb) };

        InsertGoal(Db, _anchor, "Active");
        WriteLease(CreateRoot(GoalsFolder, _anchor.Value[..8]), _anchor, ExitedPid);
        GoalBuildRootFixture.IndexExistingRoots(Db, Storage);
    }

    [Fact]
    public void Sweep_ReclaimsAgedLeaselessRootAndReportsPathAndBytes()
    {
        var root = CreateRoot(GoalsFolder, "aaaa0001");

        var result = Sweep();

        Assert.False(Directory.Exists(root));
        Assert.Empty(Directory.EnumerateFileSystemEntries(ReclaimFolder));
        Assert.Equal(ReclaimedEvent(root), Assert.Single(ReclaimedEvents(result)));
        Assert.Contains($" reclaimed=1 bytes={PayloadBytes} ", UnstoredSummary(result));
    }

    [Fact]
    public void Sweep_KeepsStoredLiveRegisteredRecentAndOutsideRoots()
    {
        var stored = CreateRoot(GoalsFolder, "bbbb0001");
        InsertGoal(Db, new GoalId("BBBB0001000000000000000000000000"), "Active");
        var live = CreateRoot(GoalsFolder, "bbbb0002");
        WriteLease(live, new GoalId("bbbb0002000000000000000000000000"), LivePid);
        var registered = CreateRoot(GoalsFolder, "bbbb0003");
        new OwnedRunRootRegistry(Db).Register(registered, OwnedRunRootPurpose.RunAttempt,
            new SpawnProcessIdentity(ExitedPid, Now.AddDays(-30), Path.Combine(_temp, "dotnet.exe")),
            "bbbb0003000000000000000000000000", null, Now.AddDays(-30));
        var recent = CreateRoot(GoalsFolder, "bbbb0004");
        File.SetLastWriteTimeUtc(PayloadPath(recent), Now.AddDays(-1).UtcDateTime);
        var outsideGoals = CreateRoot(Path.Combine(Storage.RootPath, "elsewhere"), "bbbb0005");
        var roots = new[] { stored, live, registered, recent, outsideGoals };
        var leasePath = Path.Combine(live, "lease", "lease.json");
        var lease = File.ReadAllText(leasePath);

        var result = Sweep();

        Assert.All(roots, AssertPayloadIntact);
        Assert.Equal(lease, File.ReadAllText(leasePath));
        Assert.Empty(ReclaimedEvents(result));
        var summary = UnstoredSummary(result);
        Assert.Contains(" inspected=3 reclaimed=0 ", summary);
        Assert.Contains("goal-stored:2", summary); // Includes the cadence anchor.
        Assert.Contains("owner-live:1", summary);
        Assert.Contains("registered-owned-root:1", summary);
        Assert.Contains("within-window:1", summary);
    }

    [Fact]
    public async Task Sweep_KeepsGoalFolderThatIsAJunction()
    {
        var target = CreateRoot(_temp, "outside");
        var link = Path.Combine(GoalsFolder, "bbbb0006");
        try
        {
            await CreateJunctionAsync(link, target);

            var result = Sweep();

            Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
            AssertPayloadIntact(target);
            Assert.Empty(ReclaimedEvents(result));
            Assert.Contains("not-contained:1", UnstoredSummary(result));
        }
        finally
        {
            // Unlink the retained junction before Dispose recursively deletes the fixture.
            if (Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0)
                Directory.Delete(link, recursive: false);
        }
    }

    [Fact]
    public void Sweep_SkipsUnstoredPassWhenADiscoveredStoreCannotBeRead()
    {
        var root = CreateRoot(GoalsFolder, "aaaa0001");
        var tenantDb = Path.Combine(Repo, ".orchestrator", "tenants", "unknown", "state.db");
        StateDbMigrations.EnsureUpToDate(tenantDb);
        InsertGoal(tenantDb, GoalBuildRootFixture.Id(2), "unknown-status");
        _state.UnstoredRetentionCursor = "00000000";

        var result = Sweep();

        AssertPayloadIntact(root);
        Assert.Contains("unavailable-stores=unknown:read-failed", result.BuildRootRetentionSummary!);
        Assert.Contains("unstored-skipped=goal-store-unavailable", result.BuildRootRetentionSummary!);
        AssertNoUnstoredEvents(result);
        Assert.Equal("00000000", _state.UnstoredRetentionCursor);
    }

    [Fact]
    public async Task Sweep_UnlinksJunctionInsideAgedRootWithoutFollowingIt()
    {
        var target = CreateRoot(_temp, "outside");
        File.SetLastWriteTimeUtc(PayloadPath(target), Now.UtcDateTime);
        var root = CreateRoot(GoalsFolder, "aaaa0002");
        var link = Path.Combine(root, "linked");
        await CreateJunctionAsync(link, target);
        Directory.SetLastWriteTimeUtc(root, Now.AddDays(-30).UtcDateTime);

        var result = Sweep();

        Assert.False(Directory.Exists(link));
        Assert.False(Directory.Exists(root));
        Assert.Empty(Directory.EnumerateFileSystemEntries(ReclaimFolder));
        AssertPayloadIntact(target);
        Assert.Equal(ReclaimedEvent(root), Assert.Single(ReclaimedEvents(result)));
    }

    [Fact]
    public void Sweep_KeepsHeldRootThenReclaimsItAfterHandleCloses()
    {
        var root = CreateRoot(GoalsFolder, "aaaa0003");
        using (new FileStream(PayloadPath(root), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var held = Sweep();

            Assert.True(Directory.Exists(root));
            Assert.Empty(ReclaimedEvents(held));
            Assert.Contains("held:1", UnstoredSummary(held));
        }
        AssertPayloadIntact(root);

        var released = Sweep();

        Assert.False(Directory.Exists(root));
        Assert.Equal(ReclaimedEvent(root), Assert.Single(ReclaimedEvents(released)));
    }

    [Fact]
    public void Sweep_ZeroDayWindowLeavesRootAndCursorUntouched()
    {
        var root = CreateRoot(GoalsFolder, "aaaa0001");
        _state.UnstoredRetentionCursor = "00000000";

        var disabled = Sweep(retentionDays: 0, terminalMaxBytes: long.MaxValue);

        AssertPayloadIntact(root);
        AssertNoUnstoredEvents(disabled);
        Assert.Equal("00000000", _state.UnstoredRetentionCursor);

        Assert.Equal(ReclaimedEvent(root), Assert.Single(ReclaimedEvents(Sweep())));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void Sweep_ResumesPastRetainedCandidatesAtTheInspectionBound()
    {
        var retained = Enumerable.Range(0, TerminalGoalSweep.MaxUnstoredBuildRootInspectionsPerSweep)
            .Select(i => CreateRoot(GoalsFolder, $"a{i:x7}", Now.AddDays(-1))).ToArray();
        var eligible = Enumerable.Range(0, 3).Select(i => CreateRoot(GoalsFolder, $"f{i:x7}")).ToArray();

        var first = Sweep();

        Assert.All(eligible, AssertPayloadIntact);
        Assert.Empty(ReclaimedEvents(first));
        Assert.Contains(" inspected=25 reclaimed=0 ", UnstoredSummary(first));
        Assert.Contains("inspection-deferred:3", UnstoredSummary(first));
        Assert.Equal(Path.GetFileName(retained[^1]), _state.UnstoredRetentionCursor);

        var second = Sweep();

        Assert.All(eligible, root => Assert.False(Directory.Exists(root)));
        Assert.All(retained, AssertPayloadIntact);
        Assert.Equal(eligible.Select(ReclaimedEvent), ReclaimedEvents(second));
    }

    private TerminalGoalSweepOwnedRootResult Sweep(int retentionDays = RetentionDays, long? terminalMaxBytes = null)
    {
        var result = TerminalGoalSweep.ReapOwnedBuildRootsCore(
            Db, Storage, _state, usesSharedStorageRoot: true,
            canonicalRepoRoot: Repo, projectRegistry: _projects, reclaimGoalRoots: false,
            policy: ConductorAutonomyPolicy.Conservative with
            {
                BuildRootRetentionDays = retentionDays,
                TerminalBuildRootMaxBytes = terminalMaxBytes
            },
            timeProvider: new FixedTimeProvider(),
            inspectGoalOwner: (pid, _) => pid == LivePid
                ? new(TerminalBuildRootOwnerLiveness.Live, "fixture owner is live")
                : new(TerminalBuildRootOwnerLiveness.Gone, "fixture owner exited"),
            goals: [(_anchor, _anchorStatus)]);
        _anchorStatus = _anchorStatus == GoalStatus.Active ? GoalStatus.Parked : GoalStatus.Active;
        Assert.NotNull(result.BuildRootRetentionSummary);
        return result;
    }

    private static string CreateRoot(string parent, string name, DateTimeOffset? writtenAt = null)
    {
        var root = Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
        File.WriteAllBytes(PayloadPath(root), Payload);
        var timestamp = (writtenAt ?? Now.AddDays(-30)).UtcDateTime;
        File.SetLastWriteTimeUtc(PayloadPath(root), timestamp);
        Directory.SetLastWriteTimeUtc(root, timestamp);
        return root;
    }

    private void WriteLease(string root, GoalId goal, int ownerPid)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "lease")).FullName;
        File.WriteAllText(Path.Combine(folder, "lease.json"), JsonSerializer.Serialize(new
        {
            goalId = goal.Value,
            repositoryRoot = Repo,
            ownerProcessId = ownerPid,
            ownerProcessStartedAt = Now.AddDays(-30),
            lastUsedAt = Now.AddDays(-30)
        }));
    }

    private static void InsertGoal(string db, GoalId goal, string status)
    {
        using var connection = new SqliteConnection($"Data Source={db};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO goals (id, status, objective, updated_at, snapshot_json) VALUES ($id, $status, 'unstored sweep wiring fixture', $updated, '{}')";
        command.Parameters.AddWithValue("$id", goal.Value);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$updated", Now.AddDays(-30).ToString("O"));
        command.ExecuteNonQuery();
    }

    private async Task CreateJunctionAsync(string link, string target)
    {
        var created = await WorkerProcessRunner.RunBufferedAsync(new(
            $"New-Item -ItemType Junction -Path '{link.Replace("'", "''")}' -Target '{target.Replace("'", "''")}' -ErrorAction Stop | Out-Null",
            _temp, TimeSpan.FromSeconds(30)), TestContext.Current.CancellationToken);
        Assert.False(created.TimedOut, "Junction creation did not finish.");
        Assert.Equal(0, created.ExitCode);
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
    }

    private static string PayloadPath(string root) => Path.Combine(root, "payload.bin");
    private static void AssertPayloadIntact(string root) => Assert.Equal(Payload, File.ReadAllBytes(PayloadPath(root)));
    private static string ReclaimedEvent(string root) =>
        FormattableString.Invariant($"{ReclaimedEventPrefix}path=\"{root}\" bytes={PayloadBytes}");

    private static IEnumerable<string> ReclaimedEvents(TerminalGoalSweepOwnedRootResult result) =>
        result.OperatorEvents.Where(line => line.StartsWith(ReclaimedEventPrefix, StringComparison.Ordinal));

    private static string UnstoredSummary(TerminalGoalSweepOwnedRootResult result) =>
        Assert.Single(result.OperatorEvents, line => line.StartsWith("SWEEP_UNSTORED_BUILD_ROOT_RETENTION ", StringComparison.Ordinal));

    private static void AssertNoUnstoredEvents(TerminalGoalSweepOwnedRootResult result) =>
        Assert.DoesNotContain(result.OperatorEvents, line => line.StartsWith("SWEEP_UNSTORED_BUILD_ROOT_", StringComparison.Ordinal));

    public void Dispose()
    {
        _state.RunRootTrigger.Dispose();
        Directory.Delete(_temp, recursive: true);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
