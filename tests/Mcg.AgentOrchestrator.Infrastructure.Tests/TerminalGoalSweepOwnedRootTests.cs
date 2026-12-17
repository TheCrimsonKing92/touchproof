using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Each sweep fixture owns its database, injected process signals and filesystem.
public sealed class TerminalGoalSweepOwnedRootTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Xunit.Theory]
    [Xunit.InlineData(5)]
    [Xunit.InlineData(6)]
    public void Sqlite_deferral_is_observable(int sqliteErrorCode)
    {
        var result = TerminalGoalSweep.ExecuteOwnedBuildRootReap(
            () => throw new SqliteException("injected owned-root registry hold", sqliteErrorCode));

        Assert.NotNull(result.DeferredReason);
        Assert.Contains($"sqlite code {sqliteErrorCode}", result.DeferredReason, StringComparison.Ordinal);
        Assert.Contains("injected owned-root registry hold", result.DeferredReason, StringComparison.Ordinal);
        Assert.Equal(0, result.ProcessedCount);
    }

    [Xunit.Fact]
    public void Console_view_reports_owned_root_deferral_and_observe_only_roots()
    {
        var result = new TerminalGoalSweepResult([])
        {
            OwnedRoots = new TerminalGoalSweepOwnedRootResult(
                ProcessedCount: 0,
                RemovedCount: 0,
                RetainedCount: 0,
                FailedCount: 0,
                ObserveOnlyReports: [@"C:\build-runs\legacy-root"],
                DeferredReason: "owned-root reap deferred: synthetic registry hold")
        };

        var output = AsyncLocalConsoleRouter.Capture(() => TerminalGoalSweepTextView.PrintTerminalGoalSweep(result));

        Assert.Contains("SWEEP_OWNED_ROOT_DEFERRED", output, StringComparison.Ordinal);
        Assert.Contains("synthetic registry hold", output, StringComparison.Ordinal);
        Assert.Contains("SWEEP_OWNED_ROOT_OBSERVED", output, StringComparison.Ordinal);
        Assert.Contains(@"C:\build-runs\legacy-root", output, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void Console_view_omits_empty_owned_root_output()
    {
        var result = new TerminalGoalSweepResult([])
        {
            OwnedRoots = new TerminalGoalSweepOwnedRootResult(0, 0, 0, 0, [])
        };

        var output = AsyncLocalConsoleRouter.Capture(() => TerminalGoalSweepTextView.PrintTerminalGoalSweep(result));

        Assert.Empty(output);
    }

    [Fact]
    public void Unchanged_index_tick_skips_the_full_row_read()
    {
        using var fixture = new GoalBuildRootFixture();
        var reads = new IndexedRowReads();
        var goals = Enumerable.Range(1, 3).Select(number =>
        {
            var id = GoalBuildRootFixture.Id(number);
            fixture.StoreGoal(id, GoalStatus.Active);
            fixture.CreateRoot(id, 1000 + number, register: true);
            return (id, GoalStatus.Active);
        }).ToArray();

        fixture.Tick(goals, LiveBuildRootOwner, state: reads.State);
        Assert.Single(reads.PreviousSnapshots);
        Assert.Equal(3, reads.State.IndexedRows!.Rows.Count);
        reads.PreviousSnapshots.Clear();

        Assert.Equal(0, fixture.Tick(goals, LiveBuildRootOwner, state: reads.State).GoalRootsExamined);
        Assert.Empty(reads.PreviousSnapshots);

        fixture.StoreGoal(GoalBuildRootFixture.Id(4), GoalStatus.Active);
        Assert.Equal(0, fixture.Tick(goals, LiveBuildRootOwner, state: reads.State).GoalRootsExamined);
        Assert.Empty(reads.PreviousSnapshots);
    }

    [Fact]
    public void Owner_recorded_by_another_connection_rereads_rows_once_and_selects_root()
    {
        using var fixture = new GoalBuildRootFixture();
        var reads = new IndexedRowReads();
        var goal = GoalBuildRootFixture.Id(1);
        fixture.StoreGoal(goal, GoalStatus.Active);
        var root = fixture.CreateRoot(goal, 1001, register: true);
        var newStart = fixture.Now.GetUtcNow();
        TerminalBuildRootOwnerInspection Inspect(int pid, DateTimeOffset? startedAt) =>
            startedAt == newStart ? new(TerminalBuildRootOwnerLiveness.Gone, "fixture owner exited")
                : LiveBuildRootOwner(pid, startedAt);
        TerminalGoalSweepOwnedRootResult Tick() => fixture.Tick([(goal, GoalStatus.Active)], Inspect, state: reads.State);

        Tick();
        Assert.Single(reads.PreviousSnapshots);
        reads.PreviousSnapshots.Clear();
        Assert.Equal(0, Tick().GoalRootsExamined);
        Assert.Empty(reads.PreviousSnapshots);

        GoalBuildRootIndex.RecordOwner(new GoalBuildRootIndex(fixture.Db), root, goal, fixture.Repo, newStart, () => { });

        Assert.Equal(1, Tick().GoalRootsExamined);
        Assert.Single(reads.PreviousSnapshots);
        var refreshed = Assert.Single(reads.State.IndexedRows!.Rows);
        Assert.Equal(root, refreshed.RootPath);
        Assert.Equal(newStart, refreshed.StartedAt);
    }

    [Fact]
    public void Row_removed_by_another_connection_rereads_rows_once_and_selects_root()
    {
        using var fixture = new GoalBuildRootFixture();
        var reads = new IndexedRowReads();
        var goal = GoalBuildRootFixture.Id(1);
        fixture.StoreGoal(goal, GoalStatus.Active);
        var root = fixture.CreateRoot(goal, 1001, register: true);
        TerminalGoalSweepOwnedRootResult Tick() =>
            fixture.Tick([(goal, GoalStatus.Active)], LiveBuildRootOwner, state: reads.State);

        Tick();
        Assert.Single(reads.PreviousSnapshots);
        Assert.Equal(root, Assert.Single(reads.State.IndexedRows!.Rows).RootPath);
        reads.PreviousSnapshots.Clear();
        Assert.Equal(0, Tick().GoalRootsExamined);
        Assert.Empty(reads.PreviousSnapshots);

        using (var connection = StateDbConnectionFactory.Open(fixture.Db, StateDbConnectionProfile.ReadWrite))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM goal_build_roots WHERE root_path=$root";
            command.Parameters.AddWithValue("$root", root);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        Assert.Equal(1, Tick().GoalRootsExamined);
        Assert.Single(reads.PreviousSnapshots);
        Assert.True(Directory.Exists(root));
        Assert.Empty(reads.State.IndexedRows!.Rows);
        reads.PreviousSnapshots.Clear();
        Assert.Equal(0, Tick().GoalRootsExamined);
        Assert.Empty(reads.PreviousSnapshots);
    }

    [Fact]
    public void Terminal_transition_without_index_change_reclaims_from_cached_rows()
    {
        using var fixture = new GoalBuildRootFixture();
        var reads = new IndexedRowReads();
        var goal = GoalBuildRootFixture.Id(1);
        fixture.StoreGoal(goal, GoalStatus.Active);
        var root = fixture.CreateRoot(goal, 1001, register: true);
        TerminalGoalSweepOwnedRootResult Tick(GoalStatus status) => fixture.Tick([(goal, status)],
            static (_, _) => new(TerminalBuildRootOwnerLiveness.Gone, "fixture owner exited"), state: reads.State);

        Tick(GoalStatus.Active);
        Assert.Single(reads.PreviousSnapshots);
        Assert.Equal(0, Tick(GoalStatus.Active).GoalRootsExamined);
        Assert.True(Directory.Exists(root));
        reads.PreviousSnapshots.Clear();

        fixture.ChangeGoal(goal, GoalStatus.Completed);
        var result = Tick(GoalStatus.Completed);

        Assert.Empty(reads.PreviousSnapshots);
        Assert.Equal(1, result.GoalRootsExamined);
        Assert.Contains("reclaimed=1", result.BuildRootRetentionSummary);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void Conductor_startup_discards_cached_rows_and_rereads_the_index()
    {
        using var fixture = new GoalBuildRootFixture();
        var reads = new IndexedRowReads();
        var goal = GoalBuildRootFixture.Id(1);
        fixture.StoreGoal(goal, GoalStatus.Active);
        var root = fixture.CreateRoot(goal, 1001, register: true);
        (GoalId, GoalStatus)[] goals = [(goal, GoalStatus.Active)];

        fixture.Tick(goals, LiveBuildRootOwner, state: reads.State);
        Assert.Single(reads.PreviousSnapshots);
        var beforeStartup = Assert.IsType<GoalBuildRootIndexSnapshot>(reads.State.IndexedRows);
        reads.PreviousSnapshots.Clear();
        fixture.Tick(goals, LiveBuildRootOwner, state: reads.State);
        Assert.Empty(reads.PreviousSnapshots);

        Directory.Delete(root, recursive: true);
        var discovered = fixture.CreateRoot(GoalBuildRootFixture.Id(2), 1002, register: false);
        TerminalGoalSweep.ReapOwnedBuildRoots(fixture.Db, reclaimGoalRoots: true,
            tempRoot: Path.Combine(fixture.Repo, "temp"), clock: fixture.Now, sweepState: reads.State,
            storageRoot: fixture.Storage, orchestratorTempParent: Path.Combine(fixture.Repo, "janitor"),
            goals: goals, goalRootFiles: fixture.Files, inspectGoalOwner: LiveBuildRootOwner, beginConductorStartup: true);

        Assert.Null(Assert.Single(reads.PreviousSnapshots));
        var afterStartup = Assert.IsType<GoalBuildRootIndexSnapshot>(reads.State.IndexedRows);
        Assert.NotSame(beforeStartup, afterStartup);
        Assert.Equal(discovered, Assert.Single(afterStartup.Rows).RootPath);
        reads.PreviousSnapshots.Clear();
        fixture.Tick(goals, LiveBuildRootOwner, state: reads.State);
        Assert.Empty(reads.PreviousSnapshots);
    }

    private static TerminalBuildRootOwnerInspection LiveBuildRootOwner(int _, DateTimeOffset? __) =>
        new(TerminalBuildRootOwnerLiveness.Live, "fixture owner is live");

    private sealed class IndexedRowReads
    {
        internal List<GoalBuildRootIndexSnapshot?> PreviousSnapshots { get; } = [];
        internal TerminalGoalSweep.OwnedRootSweepState State { get; }

        internal IndexedRowReads() => State = new() { OnBuildRootRowsRead = Capture };

        private void Capture() => PreviousSnapshots.Add(State.IndexedRows);
    }

    [Fact]
    public void Unchanged_sweep_performs_no_registered_or_observer_operations()
    {
        using var fixture = new SweepFixture();
        fixture.RegisterLocal("first", 1);
        fixture.RegisterLocal("second", 2);
        fixture.Files.RunsLastWrite = fixture.Clock.Now;

        Assert.Equal(2, fixture.Sweep().RetainedCount);
        Assert.Equal(2, fixture.Processes.Inspections.Count);
        Assert.Equal(2, fixture.Processes.WatchCalls);
        Assert.Equal(2, fixture.Store.Writes);
        Assert.Equal(1, fixture.Store.ForeignScans);
        Assert.Equal(1, fixture.Files.Enumerations);

        fixture.ResetCounts();
        fixture.Clock.Now += TimeSpan.FromMinutes(1);
        var unchanged = fixture.Sweep();

        Assert.Equal(0, unchanged.ProcessedCount);
        Assert.Empty(fixture.Processes.Inspections);
        Assert.Equal(0, fixture.Processes.WatchCalls);
        Assert.Equal(0, fixture.Store.Writes);
        Assert.Equal(0, fixture.Store.ForeignScans);
        Assert.Equal(0, fixture.Files.Enumerations);
    }

    [Fact]
    public void Recorded_owner_exit_removes_the_root_on_the_next_sweep()
    {
        using var fixture = new SweepFixture();
        var path = fixture.RegisterLocal("owner-exit", 1);
        Assert.Equal(1, fixture.Sweep().RetainedCount);
        Assert.True(fixture.Files.DirectoryExists(path));
        fixture.ResetCounts();

        fixture.Processes.End(1);
        Assert.Equal(1, fixture.Sweep().RemovedCount);

        Assert.Equal(1, Assert.Single(fixture.Processes.Inspections));
        Assert.Equal(1, fixture.Store.Writes);
        Assert.Equal(0, fixture.Processes.WatchCalls);
        Assert.False(fixture.Processes.IsWatching(1));
        Assert.False(fixture.Files.DirectoryExists(path));
    }

    [Fact(Skip = "Requires Windows process exit event registration.", SkipUnless = nameof(IsWindows))]
    public void Owner_exit_between_lookup_and_watch_registration_is_signaled()
    {
        using var child = HandleListProcessLauncher.Start(new ProcessStartInfo("cmd.exe", "/d /q /c set /p owner=")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true
        });
        try
        {
            using var identityProcess = Process.GetProcessById(child.Id);
            var owner = SpawnedProcessIdentity.Read(identityProcess);
            using var watchProcess = Process.GetProcessById(child.Id);
            var signals = 0;
            using var watch = SystemOwnedRunRootProcessInspector.WatchForExit(owner,
                () => Interlocked.Increment(ref signals), pid =>
                {
                    Assert.Equal(child.Id, pid);
                    child.StandardInput.Close();
                    Assert.True(child.WaitForExit(120_000), "The owner did not exit after input closed.");
                    return watchProcess;
                });

            Assert.Null(watch);
            Assert.Equal(1, Volatile.Read(ref signals));
        }
        finally { ProcessTreeGuiSuppressionTestsHandleListSupport.Stop(child); }
    }

    [Fact]
    public void Registration_is_examined_on_the_next_sweep()
    {
        using var fixture = new SweepFixture();
        Assert.Equal(0, fixture.Sweep().ProcessedCount);
        fixture.ResetCounts();

        fixture.RegisterLocal("new", 2);
        Assert.Equal(1, fixture.Sweep().RetainedCount);

        Assert.Equal(2, Assert.Single(fixture.Processes.Inspections));
        Assert.Equal(1, fixture.Processes.WatchCalls);
        Assert.Equal(1, fixture.Store.ForeignScans);
        Assert.Equal(0, fixture.Files.Enumerations);
    }

    [Fact]
    public void Release_removes_the_root_on_the_next_sweep_without_inspecting_its_owner()
    {
        using var fixture = new SweepFixture();
        var path = fixture.RegisterLocal("released", 1);
        Assert.Equal(1, fixture.Sweep().RetainedCount);
        fixture.ResetCounts();

        fixture.Release(path);
        Assert.Equal(1, fixture.Sweep().RemovedCount);

        Assert.Empty(fixture.Processes.Inspections);
        Assert.Equal(1, fixture.Store.Writes);
        Assert.False(fixture.Processes.IsWatching(1));
        Assert.False(fixture.Files.DirectoryExists(path));
    }

    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(2, 2, false)]
    [InlineData(1, 2, false)]
    [InlineData(1, 2, true)]
    public void Release_removes_the_root_on_the_next_paginated_sweep(int pagesSwept, int releasePage, bool finishPagination)
    {
        using var fixture = new SweepFixture();
        const int pageSize = TerminalGoalSweep.MaxOwnedBuildRootsPerSweep;
        var releasedOwner = (releasePage - 1) * pageSize + 1;
        var paths = Enumerable.Range(1, pagesSwept * pageSize + 1)
            .Select(pid => fixture.RegisterLocal($"run-{pid}", pid)).ToArray();

        for (var page = 0; page < pagesSwept; page++)
        {
            fixture.ResetCounts();
            Assert.Equal(pageSize, fixture.Sweep().RetainedCount);
            Assert.Equal(Enumerable.Range(page * pageSize + 1, pageSize), fixture.Processes.Inspections);
        }

        if (finishPagination)
        {
            Assert.Equal(1, fixture.Sweep().RetainedCount);
            Assert.Equal(0, fixture.Sweep().ProcessedCount);
        }

        var path = paths[releasedOwner - 1];
        fixture.ResetCounts();
        fixture.Release(path);

        Assert.Equal(1, fixture.Sweep().RemovedCount);
        Assert.False(fixture.Files.DirectoryExists(path));
        Assert.DoesNotContain(releasedOwner, fixture.Processes.Inspections);
        Assert.True(fixture.Processes.IsWatching(releasedOwner == 1 ? 2 : 1));
    }

    [Fact]
    public void Consecutive_tail_releases_each_remove_the_root_on_the_next_sweep()
    {
        using var fixture = new SweepFixture();
        const int pageSize = TerminalGoalSweep.MaxOwnedBuildRootsPerSweep;
        var paths = Enumerable.Range(1, pageSize + 2)
            .Select(pid => fixture.RegisterLocal($"run-{pid}", pid)).ToArray();

        Assert.Equal(pageSize, fixture.Sweep().RetainedCount);
        Assert.Equal(2, fixture.Sweep().RetainedCount);
        Assert.Equal(0, fixture.Sweep().ProcessedCount);

        foreach (var path in paths.Skip(pageSize))
        {
            Assert.True(fixture.Files.DirectoryExists(path));
            fixture.Release(path);

            Assert.Equal(1, fixture.Sweep().RemovedCount);
            Assert.False(fixture.Files.DirectoryExists(path));
        }
    }

    [Fact]
    public void Blocked_cleanup_is_retried_at_its_deadline()
    {
        using var fixture = new SweepFixture();
        var path = fixture.RegisterLocal("blocked", 1);
        fixture.Release(path);
        fixture.Files.FailDeletion = true;
        Assert.Equal(1, fixture.Sweep().FailedCount);
        Assert.True(fixture.Files.DirectoryExists(path));

        fixture.ResetCounts();
        fixture.Files.FailDeletion = false;
        fixture.Clock.Now += TimeSpan.FromMinutes(5) - TimeSpan.FromTicks(1);
        Assert.Equal(0, fixture.Sweep().ProcessedCount);
        Assert.Equal(0, fixture.Store.Writes);
        Assert.Equal(0, fixture.Store.ForeignScans);

        fixture.Clock.Now += TimeSpan.FromTicks(1);
        Assert.Equal(1, fixture.Sweep().RemovedCount);
        Assert.Equal(1, fixture.Store.Writes);
        Assert.Equal(1, fixture.Store.ForeignScans);
        Assert.False(fixture.Files.DirectoryExists(path));
    }

    [Fact]
    public void Foreign_owner_exit_reconciles_the_absent_released_root_on_the_next_sweep()
    {
        using var fixture = new SweepFixture();
        var foreign = Path.Combine(fixture.Storage.RootPath + "-other", "runs", "foreign");
        fixture.Register(foreign, 1);
        fixture.Release(foreign);
        Assert.False(fixture.Files.DirectoryExists(foreign));
        Assert.Equal(0, fixture.Sweep().ForeignRowsReconciledCount);
        Assert.True(fixture.Processes.IsWatching(1));
        fixture.ResetCounts();

        fixture.Processes.End(1);
        Assert.Equal(1, fixture.Sweep().ForeignRowsReconciledCount);

        Assert.Equal(1, Assert.Single(fixture.Processes.Inspections));
        Assert.Equal(1, fixture.Store.ForeignScans);
        Assert.Equal(1, fixture.Store.Writes);
        Assert.Empty(fixture.Registry.ReadForeignBatch(fixture.Storage, 1));
        Assert.Equal(0, fixture.Sweep().ForeignRowsReconciledCount);
    }

    [Fact]
    public void Changed_runs_directory_reports_a_new_root_once()
    {
        using var fixture = new SweepFixture();
        Assert.Empty(fixture.Sweep().ObserveOnlyReports);
        fixture.ResetCounts();

        var path = fixture.LocalPath("unregistered");
        fixture.Files.Paths.Add(path);
        fixture.Files.RunsLastWrite = fixture.Clock.Now;
        Assert.EndsWith(path, Assert.Single(fixture.Sweep().ObserveOnlyReports), StringComparison.Ordinal);
        Assert.Equal(1, fixture.Files.Enumerations);

        Assert.Empty(fixture.Sweep().ObserveOnlyReports);
        Assert.Equal(1, fixture.Files.Enumerations);
        fixture.Files.RunsLastWrite = fixture.Clock.Now.AddSeconds(-1);
        Assert.Empty(fixture.Sweep().ObserveOnlyReports);
        Assert.Equal(2, fixture.Files.Enumerations);
        Assert.Equal(0, fixture.Store.ForeignScans);
    }

    [Fact]
    public void Temp_artifact_watches_distinguish_owners_with_the_same_pid()
    {
        using var fixture = new GoalBuildRootFixture();
        var watcher = new GoalBuildRootChangeTriggerTests.OwnerExitWatchProbe();
        using var exits = new OwnerExitWatchSet(watcher);
        var state = new TerminalGoalSweep.OwnedRootSweepState { TempArtifactOwnerExits = exits };
        var start = fixture.Now.GetUtcNow();
        var exiting = new TempArtifactOwner(1001, start);
        var live = new TempArtifactOwner(1001, start.AddTicks(1));
        var exitingPath = RecordTempCapture(fixture, exiting);
        var livePath = RecordTempCapture(fixture, live);
        var inspections = new List<TempArtifactOwner>();
        var exited = false;

        for (var tick = 0; tick < 4; tick++)
        {
            Assert.Contains(Tick().OperatorEvents, line => line.Contains("trigger=none entries_enumerated=0"));
            Assert.True(File.Exists(exitingPath));
            Assert.True(File.Exists(livePath));
        }
        Assert.Equal(new[] { exiting, live }, inspections.OrderBy(owner => owner.StartedAt));
        Assert.Equal(2, watcher.Attempts.Count);
        inspections.Clear();

        exited = true;
        Assert.Single(watcher.Subscriptions, watch => watch.Owner.StartedAt == exiting.StartedAt).SignalExit();
        Assert.Contains(Tick().OperatorEvents, line => line.Contains("trigger=owner-ended records_removed=1"));
        Assert.Equal(new[] { exiting }, inspections);
        Assert.False(File.Exists(exitingPath));
        Assert.True(File.Exists(livePath));
        Assert.Equal(2, watcher.Attempts.Count);

        TerminalGoalSweepOwnedRootResult Tick() =>
            TerminalGoalSweep.ReapOwnedBuildRoots(fixture.Db, reclaimGoalRoots: false,
                tempRoot: Path.Combine(fixture.Repo, "temp"), clock: fixture.Now,
                sweepState: state, storageRoot: fixture.Storage, orchestratorTempParent: Path.Combine(fixture.Repo, "janitor"),
                inspectGoalOwner: (pid, startedAt) =>
                {
                    var owner = new TempArtifactOwner(pid, startedAt!.Value);
                    inspections.Add(owner);
                    return new(exited && owner == exiting ? TerminalBuildRootOwnerLiveness.Gone :
                        TerminalBuildRootOwnerLiveness.Live, "fixture");
                });
    }

    [Fact]
    public void Conductor_startup_disposes_and_recreates_both_owner_watch_sets_and_triggers()
    {
        using var fixture = new GoalBuildRootFixture();
        var watcher = new GoalBuildRootChangeTriggerTests.OwnerExitWatchProbe();
        var state = new TerminalGoalSweep.OwnedRootSweepState { OwnerExitWatcher = watcher };
        var id = GoalBuildRootFixture.Id(1);
        fixture.CreateRoot(id, 1001, register: true);
        var row = Assert.Single(fixture.Index.ReadAll(fixture.Storage));
        RecordTempCapture(fixture, new TempArtifactOwner(row.ProcessId!.Value, row.StartedAt!.Value));
        var inspections = 0;

        try
        {
            Tick();
            var buildTrigger = state.BuildRootTrigger;
            var tempTrigger = state.TempArtifactTrigger;
            var buildExits = Assert.IsType<OwnerExitWatchSet>(state.BuildRootOwnerExits);
            var tempExits = Assert.IsType<OwnerExitWatchSet>(state.TempArtifactOwnerExits);
            Assert.NotSame(buildExits, tempExits);
            var oldSubscriptions = watcher.Subscriptions.ToArray();
            Assert.Equal(2, oldSubscriptions.Length);
            Assert.Equal(oldSubscriptions[0].Owner, oldSubscriptions[1].Owner);
            Assert.All(oldSubscriptions, watch => Assert.Equal(0, watch.Disposals));

            Tick(startup: true);

            Assert.NotSame(buildTrigger, state.BuildRootTrigger);
            Assert.NotSame(tempTrigger, state.TempArtifactTrigger);
            Assert.NotSame(buildExits, state.BuildRootOwnerExits);
            Assert.NotSame(tempExits, state.TempArtifactOwnerExits);
            Assert.Equal(4, watcher.Subscriptions.Count);
            Assert.All(oldSubscriptions, watch =>
            {
                Assert.Equal(1, watch.Disposals);
                watch.SignalExit();
            });
            Assert.Equal(0, buildExits.Version);
            Assert.Equal(0, tempExits.Version);
            Assert.Equal(2, inspections);
            Tick();
            Assert.Equal(2, inspections);
        }
        finally
        {
            state.BuildRootOwnerExits?.Dispose();
            state.TempArtifactOwnerExits?.Dispose();
        }

        void Tick(bool startup = false) =>
            TerminalGoalSweep.ReapOwnedBuildRoots(fixture.Db, reclaimGoalRoots: false,
                tempRoot: Path.Combine(fixture.Repo, "temp"), clock: fixture.Now,
                sweepState: state, storageRoot: fixture.Storage, orchestratorTempParent: Path.Combine(fixture.Repo, "janitor"),
                goals: [(id, GoalStatus.Active)], goalRootFiles: fixture.Files,
                inspectGoalOwner: (_, _) =>
                {
                    inspections++;
                    return new(TerminalBuildRootOwnerLiveness.Live, "fixture owner live");
                }, beginConductorStartup: startup);
    }

    private static string RecordTempCapture(GoalBuildRootFixture fixture, TempArtifactOwner owner)
    {
        var tempRoot = Directory.CreateDirectory(Path.Combine(fixture.Repo, "temp")).FullName;
        var path = Path.Combine(tempRoot, $"mcg-acc-{Guid.NewGuid():N}.out");
        File.WriteAllText(path, "log");
        new TempArtifactOwnerLedger(Path.Combine(fixture.Repo, "janitor")).RecordCreated(TempArtifactKind.Capture, path, owner);
        return path;
    }

    private sealed class SweepFixture : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("owned-root-trigger-");
        private readonly string _database;
        private readonly TerminalGoalSweep.OwnedRootSweepState _state;

        internal SweepFixture()
        {
            _database = Path.Combine(_temp.FullName, "state.db");
            StateDbMigrations.EnsureUpToDate(_database);
            Storage = new(Path.Combine(_temp.FullName, "storage"));
            Registry = new(_database);
            Store = new(Registry);
            _state = new()
            {
                RunRootProcessInspector = Processes,
                RunRootFiles = Files,
                RunRootDirectories = Files,
                RunRootStoreFactory = _ => Store,
                RunRootClock = Clock
            };
        }

        internal DotnetBuildStorageRoot Storage { get; }
        internal OwnedRunRootRegistry Registry { get; }
        internal CountingStore Store { get; }
        internal CountingProcesses Processes { get; } = new();
        internal CountingFiles Files { get; } = new();
        internal SweepClock Clock { get; } = new();

        internal TerminalGoalSweepOwnedRootResult Sweep() => TerminalGoalSweep.ReapOwnedBuildRootsCore(
            _database, Storage, _state, canonicalRepoRoot: _temp.FullName, reclaimGoalRoots: false, timeProvider: Clock);

        internal string LocalPath(string name) => Path.Combine(Storage.RootPath, "runs", name);

        internal string RegisterLocal(string name, int pid)
        {
            var path = LocalPath(name);
            Files.Paths.Add(path);
            Register(path, pid);
            return path;
        }

        internal void Register(string path, int pid)
        {
            Processes.Live.Add(pid);
            Registry.Register(path, OwnedRunRootPurpose.RunAttempt, new(pid, Clock.Now, "owner"), null, null, Clock.Now);
        }

        internal void Release(string path) => Registry.Release(path, OwnedRunRootReleaseOutcome.Failed, Clock.Now);

        internal void ResetCounts()
        {
            Processes.Inspections.Clear();
            Processes.WatchCalls = 0;
            Files.Enumerations = 0;
            Store.Writes = Store.ForeignScans = 0;
        }

        public void Dispose()
        {
            _state.RunRootTrigger.Dispose();
            _temp.Delete(recursive: true);
        }
    }

    private sealed class SweepClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CountingProcesses : IOwnedRunRootProcessInspector
    {
        private readonly Dictionary<int, Action> _onExit = [];
        internal HashSet<int> Live { get; } = [];
        internal List<int> Inspections { get; } = [];
        internal int WatchCalls { get; set; }

        public OwnedRunRootOwnerInspection Inspect(SpawnProcessIdentity owner)
        {
            Inspections.Add(owner.ProcessId);
            return Live.Contains(owner.ProcessId)
                ? new(OwnedRunRootOwnerLiveness.Live, "test owner live")
                : new(OwnedRunRootOwnerLiveness.Gone, "test owner gone");
        }

        public IDisposable WatchForExit(SpawnProcessIdentity owner, Action onExited)
        {
            WatchCalls++;
            _onExit.Add(owner.ProcessId, onExited);
            return new Subscription(() => _onExit.Remove(owner.ProcessId));
        }

        internal bool IsWatching(int pid) => _onExit.ContainsKey(pid);

        internal void End(int pid)
        {
            Assert.True(Live.Remove(pid));
            _onExit[pid]();
        }

        private sealed class Subscription(Action remove) : IDisposable
        {
            public void Dispose() => remove();
        }
    }

    private sealed class CountingFiles : IOwnedRunRootFileSystem, IOwnedRunRootDirectoryEnumerator
    {
        internal HashSet<string> Paths { get; } = [];
        internal DateTimeOffset? RunsLastWrite { get; set; }
        internal int Enumerations { get; set; }
        internal bool FailDeletion { get; set; }

        public bool DirectoryExists(string path) => Paths.Contains(path);
        public bool IsDirectoryAbsent(string path) => !Paths.Contains(path);
        public DateTimeOffset? GetLastWriteTimeUtc(string path) => RunsLastWrite;

        public void DeleteDirectory(string path)
        {
            if (FailDeletion)
                throw new IOException("injected cleanup failure");
            Assert.True(Paths.Remove(path));
        }

        public OwnedRunRootDirectoryPage EnumerateBuildRoots(string storageRoot, int afterIndex, int maxRoots)
        {
            Enumerations++;
            return new(Paths.ToArray(), 0);
        }
    }

    private sealed class CountingStore(IOwnedRunRootStore inner) : IOwnedRunRootStore
    {
        internal int ForeignScans { get; set; }
        internal int Writes { get; set; }

        public IReadOnlyList<OwnedRunRootEntry> ReadBatch(
            long afterId, int maxCount, DateTimeOffset now, DotnetBuildStorageRoot? storageRoot = null) =>
            inner.ReadBatch(afterId, maxCount, now, storageRoot);

        public IReadOnlyList<OwnedRunRootEntry> ReadForeignBatch(DotnetBuildStorageRoot storageRoot, int maxCount)
        {
            ForeignScans++;
            return inner.ReadForeignBatch(storageRoot, maxCount);
        }

        public IReadOnlySet<string> ReadRegisteredPaths(IReadOnlyList<string> paths) => inner.ReadRegisteredPaths(paths);

        public void Register(string path, OwnedRunRootPurpose purpose, SpawnProcessIdentity owner,
            string? goalId, string? dispatchId, DateTimeOffset now)
        {
            Writes++;
            inner.Register(path, purpose, owner, goalId, dispatchId, now);
        }

        public void Release(string path, OwnedRunRootReleaseOutcome outcome, DateTimeOffset now)
        {
            Writes++;
            inner.Release(path, outcome, now);
        }

        public void MarkRemoved(string path, DateTimeOffset now)
        {
            Writes++;
            inner.MarkRemoved(path, now);
        }

        public void MarkCleanupFailure(string path, string evidence, DateTimeOffset nextAttemptAfter, DateTimeOffset now)
        {
            Writes++;
            inner.MarkCleanupFailure(path, evidence, nextAttemptAfter, now);
        }

        public void RecordRetention(string path, string evidence, DateTimeOffset now)
        {
            Writes++;
            inner.RecordRetention(path, evidence, now);
        }
    }
}
