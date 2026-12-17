using System.Reflection;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class GoalBuildRootChangeTriggerTests
{
    [Fact]
    public void Unchanged_tick_examines_no_build_root_after_hours()
    {
        using var fixture = new GoalBuildRootFixture();
        var goals = Enumerable.Range(1, 3).Select(number =>
        {
            var id = GoalBuildRootFixture.Id(number);
            fixture.CreateRoot(id, 1000 + number, register: true);
            return (id, GoalStatus.Active);
        }).ToArray();

        fixture.Tick(goals, Live);
        Assert.Single(fixture.Files.Listings);
        fixture.Files.Clear();
        fixture.Now.Advance(TimeSpan.FromHours(6));
        Assert.Equal(0, fixture.Tick(goals, Live).GoalRootsExamined);
        Assert.Empty(fixture.Files.Listings);
        Assert.Empty(fixture.Files.LeaseReads);
        Assert.Empty(fixture.Files.SizeWalks);
    }

    [Fact]
    public void Terminal_transition_and_ended_owner_are_reaped_next_tick_and_live_root_is_not_examined()
    {
        using var fixture = new GoalBuildRootFixture();
        var transitioning = GoalBuildRootFixture.Id(1);
        var exiting = GoalBuildRootFixture.Id(2);
        var unrelated = GoalBuildRootFixture.Id(3);
        var transitioningRoot = fixture.CreateRoot(transitioning, 1001, register: true);
        var exitingRoot = fixture.CreateRoot(exiting, 1002, register: true);
        var unrelatedRoot = fixture.CreateRoot(unrelated, 1003, register: true);
        fixture.StoreGoal(transitioning, GoalStatus.Active);
        fixture.StoreGoal(exiting, GoalStatus.Completed);
        fixture.StoreGoal(unrelated, GoalStatus.Active);
        var exitingOwnerGone = false;
        TerminalBuildRootOwnerInspection Inspect(int pid, DateTimeOffset? _) =>
            pid == 1001 || (pid == 1002 && exitingOwnerGone)
                ? new(TerminalBuildRootOwnerLiveness.Gone, "fixture owner exited") : Live(pid, null);

        fixture.Tick([(transitioning, GoalStatus.Active), (exiting, GoalStatus.Completed), (unrelated, GoalStatus.Active)], Inspect);
        Assert.True(Directory.Exists(transitioningRoot));
        Assert.True(Directory.Exists(exitingRoot));
        fixture.Files.Clear();
        fixture.ChangeGoal(transitioning, GoalStatus.Completed);
        exitingOwnerGone = true;

        var tick = fixture.Tick([(transitioning, GoalStatus.Completed), (exiting, GoalStatus.Completed), (unrelated, GoalStatus.Active)], Inspect);
        Assert.Equal(2, tick.GoalRootsExamined);
        Assert.False(Directory.Exists(transitioningRoot));
        Assert.False(Directory.Exists(exitingRoot));
        Assert.True(Directory.Exists(unrelatedRoot));
        Assert.Empty(fixture.Files.Listings);
        Assert.Contains(transitioningRoot, fixture.Files.LeaseReads);
        Assert.Contains(exitingRoot, fixture.Files.LeaseReads);
        Assert.DoesNotContain(unrelatedRoot, fixture.Files.LeaseReads);
        Assert.DoesNotContain(unrelatedRoot, fixture.Files.SizeWalks);
        Assert.Equal(unrelatedRoot, Assert.Single(fixture.Index.ReadAll(fixture.Storage)).RootPath);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(86400)]
    public void Pass_admission_ignores_build_root_reap_interval_setting(int intervalSeconds)
    {
        using var fixture = new GoalBuildRootFixture();
        var goal = GoalBuildRootFixture.Id(1);
        var root = fixture.CreateRoot(goal, 1001, register: true);
        fixture.StoreGoal(goal, GoalStatus.Completed);
        var policy = ConductorAutonomyPolicy.Conservative with
        {
            BuildRootRetentionDays = 1,
            BuildRootReapIntervalSeconds = intervalSeconds
        };
        policy = ConductorAutonomyPolicy.ParseJson(policy.ToJson());
        Assert.Equal(intervalSeconds, policy.BuildRootReapIntervalSeconds);
        var ownerEnded = false;
        TerminalBuildRootOwnerInspection Inspect(int pid, DateTimeOffset? time) =>
            ownerEnded ? new(TerminalBuildRootOwnerLiveness.Gone, "fixture owner exited") : Live(pid, time);
        TerminalGoalSweepOwnedRootResult Tick() => fixture.Tick([(goal, GoalStatus.Completed)], Inspect, policy);

        Tick();
        fixture.Files.Clear();
        fixture.Now.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(0, Tick().GoalRootsExamined);
        Assert.Empty(fixture.Files.LeaseReads);
        ownerEnded = true;
        Assert.Equal(1, Tick().GoalRootsExamined);
        Assert.False(Directory.Exists(root));

        foreach (var method in new[] { nameof(TerminalGoalSweep.Run), nameof(TerminalGoalSweep.ReapOwnedBuildRoots) })
            Assert.DoesNotContain(typeof(TerminalGoalSweep).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(candidate => candidate.Name == method).SelectMany(candidate => candidate.GetParameters()),
                parameter => parameter.Name == "buildRootReapIntervalSeconds");
    }

    [Fact]
    public void Owner_exit_drains_capped_work_on_the_next_tick_without_examining_unrelated_roots()
    {
        using var fixture = new GoalBuildRootFixture();
        var goals = Enumerable.Range(1, TerminalGoalSweep.MaxTerminalBuildRootReclaimsPerSweep + 1)
            .Select(number => (GoalBuildRootFixture.Id(number), GoalStatus.Completed)).ToList();
        var roots = goals.Select(goal =>
        {
            fixture.StoreGoal(goal.Item1, goal.Item2);
            return fixture.CreateRoot(goal.Item1, 1001, register: true);
        }).ToArray();
        var unrelated = GoalBuildRootFixture.Id(100);
        var unrelatedRoot = fixture.CreateRoot(unrelated, 1002, register: true);
        fixture.StoreGoal(unrelated, GoalStatus.Active);
        goals.Add((unrelated, GoalStatus.Active));
        var ended = false;
        TerminalBuildRootOwnerInspection Inspect(int pid, DateTimeOffset? start) =>
            pid == 1001 && ended ? new(TerminalBuildRootOwnerLiveness.Gone, "fixture owner exited") : Live(pid, start);

        fixture.Tick(goals, Inspect);
        ended = true;
        fixture.Tick(goals, Inspect);
        var pending = Assert.Single(roots, Directory.Exists);

        fixture.Files.Clear();
        Assert.Equal(1, fixture.Tick(goals, Inspect).GoalRootsExamined);
        Assert.False(Directory.Exists(pending));
        Assert.True(Directory.Exists(unrelatedRoot));
        Assert.All(fixture.Files.LeaseReads, path => Assert.Equal(pending, path));
        Assert.All(fixture.Files.SizeWalks, path => Assert.Equal(pending, path));
        Assert.Empty(fixture.Files.Listings);
        Assert.Equal(0, fixture.Tick(goals, Inspect).GoalRootsExamined);
    }

    [Fact]
    public void Unknown_owner_is_rechecked_without_file_work_until_it_resolves()
    {
        using var fixture = new GoalBuildRootFixture();
        var goal = GoalBuildRootFixture.Id(1);
        var root = fixture.CreateRoot(goal, 1001, register: true);
        fixture.StoreGoal(goal, GoalStatus.Completed);
        var queries = 0;
        var ended = false;
        TerminalBuildRootOwnerInspection Inspect(int pid, DateTimeOffset? _)
        {
            queries++;
            return ended ? new(TerminalBuildRootOwnerLiveness.Mismatched, "fixture PID reused") :
                new(TerminalBuildRootOwnerLiveness.Unknown, "fixture start time unavailable");
        }

        Assert.Equal(0, fixture.Tick([(goal, GoalStatus.Completed)], Inspect).GoalRootsExamined);
        fixture.Files.Clear();
        Assert.Equal(0, fixture.Tick([(goal, GoalStatus.Completed)], Inspect).GoalRootsExamined);
        Assert.Equal(2, queries);
        Assert.Empty(fixture.Files.Listings);
        Assert.Empty(fixture.Files.LeaseReads);
        Assert.Empty(fixture.Files.SizeWalks);
        Assert.True(Directory.Exists(root));

        ended = true;
        Assert.Equal(1, fixture.Tick([(goal, GoalStatus.Completed)], Inspect).GoalRootsExamined);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void Size_budget_uses_an_unchanged_roots_persisted_size_without_walking_it()
    {
        using var fixture = new GoalBuildRootFixture();
        var terminal = GoalBuildRootFixture.Id(1);
        var active = GoalBuildRootFixture.Id(2);
        var terminalRoot = fixture.CreateRoot(terminal, 1001, register: true);
        var activeRoot = fixture.CreateRoot(active, 1002, register: true);
        fixture.StoreGoal(terminal, GoalStatus.Completed);
        fixture.StoreGoal(active, GoalStatus.Active);
        var activeRow = Assert.Single(fixture.Index.ReadAll(fixture.Storage), row => row.RootPath == activeRoot);
        fixture.Index.RecordSize(activeRow, new(100_000, true));
        var policy = ConductorAutonomyPolicy.Conservative with { TerminalBuildRootMaxBytes = 100_000 };
        var result = fixture.Tick([(terminal, GoalStatus.Completed), (active, GoalStatus.Active)],
            (pid, startedAt) => pid == 1001
                ? new(TerminalBuildRootOwnerLiveness.Gone, "fixture owner exited") : Live(pid, startedAt), policy);

        Assert.Equal(1, result.GoalRootsExamined);
        Assert.False(Directory.Exists(terminalRoot));
        Assert.True(Directory.Exists(activeRoot));
        Assert.DoesNotContain(activeRoot, fixture.Files.LeaseReads);
        Assert.DoesNotContain(activeRoot, fixture.Files.SizeWalks);
    }

    private static TerminalBuildRootOwnerInspection Live(int pid, DateTimeOffset? start) =>
        new(TerminalBuildRootOwnerLiveness.Live, $"fixture live pid={pid}");

    [Fact]
    public void Watched_owners_are_inspected_once_across_unchanged_ticks()
    {
        using var fixture = new GoalBuildRootFixture();
        var watcher = new OwnerExitWatchProbe();
        using var exits = new OwnerExitWatchSet(watcher);
        var state = new TerminalGoalSweep.OwnedRootSweepState { BuildRootOwnerExits = exits };
        var pids = new[] { 1001, 1002, 1003 };
        var goals = pids.Select(pid =>
        {
            var id = GoalBuildRootFixture.Id(pid);
            fixture.CreateRoot(id, pid, register: true);
            return (id, GoalStatus.Active);
        }).ToArray();
        var inspections = new List<int>();

        for (var tick = 0; tick < 4; tick++)
            Assert.Equal(0, fixture.Tick(goals, Inspect, state: state).GoalRootsExamined);

        Assert.Equal(pids, inspections.Order());
        Assert.Equal(pids, watcher.Attempts.Select(owner => owner.ProcessId).Order());

        TerminalBuildRootOwnerInspection Inspect(int pid, DateTimeOffset? start)
        {
            inspections.Add(pid);
            return Live(pid, start);
        }
    }

    [Fact]
    public void Watched_exit_reinspects_only_that_owner_and_selects_its_root()
    {
        using var fixture = new GoalBuildRootFixture();
        var watcher = new OwnerExitWatchProbe();
        using var exits = new OwnerExitWatchSet(watcher);
        var state = new TerminalGoalSweep.OwnedRootSweepState { BuildRootOwnerExits = exits };
        var completed = GoalBuildRootFixture.Id(1);
        var active = GoalBuildRootFixture.Id(2);
        var exitingRoot = fixture.CreateRoot(completed, 1001, register: true);
        var liveRoot = fixture.CreateRoot(active, 1002, register: true);
        fixture.StoreGoal(completed, GoalStatus.Completed);
        fixture.StoreGoal(active, GoalStatus.Active);
        (GoalId, GoalStatus)[] goals = [(completed, GoalStatus.Completed), (active, GoalStatus.Active)];
        var inspections = new List<int>();
        var exited = false;

        fixture.Tick(goals, Inspect, state: state);
        Assert.True(Directory.Exists(exitingRoot));
        Assert.True(Directory.Exists(liveRoot));
        Assert.Equal(new[] { 1001, 1002 }, inspections.Order());
        inspections.Clear();
        exited = true;
        Assert.Single(watcher.Subscriptions, watch => watch.Owner.ProcessId == 1001).SignalExit();
        Assert.Equal(1, exits.Version);

        Assert.Equal(1, fixture.Tick(goals, Inspect, state: state).GoalRootsExamined);
        Assert.Equal(new[] { 1001 }, inspections);
        Assert.False(Directory.Exists(exitingRoot));
        Assert.True(Directory.Exists(liveRoot));
        Assert.Equal(2, watcher.Attempts.Count);

        TerminalBuildRootOwnerInspection Inspect(int pid, DateTimeOffset? start)
        {
            inspections.Add(pid);
            return exited && pid == 1001
                ? new(TerminalBuildRootOwnerLiveness.Gone, "fixture owner exited")
                : Live(pid, start);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unavailable_watch_or_exit_during_registration_keeps_inspection_due(bool exitDuringRegistration)
    {
        using var fixture = new GoalBuildRootFixture();
        var watcher = new OwnerExitWatchProbe(available: exitDuringRegistration, exitDuringRegistration: exitDuringRegistration);
        using var exits = new OwnerExitWatchSet(watcher);
        var state = new TerminalGoalSweep.OwnedRootSweepState { BuildRootOwnerExits = exits };
        var active = GoalBuildRootFixture.Id(1);
        fixture.CreateRoot(active, 1001, register: true);
        var inspections = 0;

        for (var tick = 0; tick < 4; tick++)
        {
            Assert.Equal(0, fixture.Tick([(active, GoalStatus.Active)], (pid, start) =>
            {
                inspections++;
                return Live(pid, start);
            }, state: state).GoalRootsExamined);
            Assert.Equal(tick + 1, inspections);
        }

        Assert.Equal(1001, Assert.Single(watcher.Attempts).ProcessId);
        Assert.Equal(exitDuringRegistration ? 1L : 0L, exits.Version);
    }

    internal sealed class OwnerExitWatchProbe(bool available = true, bool exitDuringRegistration = false)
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
}
