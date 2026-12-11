using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each instance creates its own storage and state database.
public sealed class BuildRootReclaimTargetReceiptTests : IDisposable
{
    private static readonly GoalId GoneGoal = new("aaaa0001000000000000000000000000");
    private static readonly GoalId LiveGoal = new("aaaa0002000000000000000000000000");
    private readonly string _temp = Directory.CreateTempSubdirectory("build-root-target-").FullName;
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow.AddDays(30);
    private DotnetBuildStorageRoot Storage => new(Path.Combine(_temp, "isolated"));
    private string Repository => Path.Combine(_temp, "repo");
    private string Db => Path.Combine(_temp, "state.db");

    [Fact]
    public void TerminalSweep_ReclaimedAndKeptRoots_ReturnsTargetsAndSameSummary()
    {
        var (gone, live) = CreateRoots();
        var lastUsed = _now.AddDays(-20);
        var index = GoalBuildRootFixture.IndexExistingRoots(Db, Storage);
        var rows = index.ReadAll(Storage);
        var result = new TerminalBuildRootRetention(Storage, Registry(), InspectOwner, new FixedClock(_now))
            .Run([new(GoneGoal.Value, GoalStatus.Completed, lastUsed), new(LiveGoal.Value, GoalStatus.Completed, lastUsed)],
                retentionDays: 1, maxReclaims: 25, maxBytes: null, index, rows,
                rows.Select(row => row.RootPath).ToHashSet(), SystemGoalBuildRootFileSystem.Instance);

        AssertTargets(result.Targets, gone, live, BuildRootReclaimTarget.TerminalGoalRetention,
            "terminal-goal window-days=1", "age");
        Assert.Equal(FormattableString.Invariant(
            $"SWEEP_BUILD_ROOT_RETENTION window-days=1 reclaimed=1 bytes={gone.Bytes} skipped=1 reasons=owner-live:1 ")
            + FormattableString.Invariant(
                $"size-budget-bytes=none goal-root-bytes={live.Bytes} retained-not-terminal-bytes=0 retained-window-bytes=0 retained-owner-bytes={live.Bytes} incomplete-roots=0 reclaimed-bytes-by-reason=age:{gone.Bytes}"),
            result.SummaryLine);
    }

    [Fact]
    public void UnstoredSweep_ReclaimedAndKeptRoots_ReturnsTargetsAndSameSummary()
    {
        var (gone, live) = CreateRoots();
        var result = new UnstoredGoalBuildRootRetention(Storage, Registry(), InspectOwner, new FixedClock(_now))
            .Run([], [], retentionDays: 7, maxInspections: 25, maxReclaimBytes: long.MaxValue, cursor: null);

        AssertTargets(result.Targets, gone, live, BuildRootReclaimTarget.UnstoredGoalRetention,
            "unstored-goal window-days=7", "lease-aged");
        Assert.Equal(FormattableString.Invariant(
            $"SWEEP_UNSTORED_BUILD_ROOT_RETENTION window-days=7 inspected=2 reclaimed=1 bytes={gone.Bytes} kept=1 reasons=owner-live:1 reclaimed-bytes-by-reason=lease-aged:{gone.Bytes}"),
            result.SummaryLine);
    }

    [Fact]
    public void OrphanReclaim_ReclaimedAndKeptRoots_ReturnsTargetsAndSameLists()
    {
        var (gone, live) = CreateRoots();
        var index = GoalBuildRootFixture.IndexExistingRoots(Db, Storage);
        var result = new GoalBuildRootReclaimer(Storage, Registry(), Repository, InspectOwner)
            .Reclaim(new HashSet<string>(), maxReclaims: 25, index, index.ReadAll(Storage),
                SystemGoalBuildRootFileSystem.Instance);

        AssertTargets(result.Targets, gone, live, BuildRootReclaimTarget.OrphanGoalReclaimer,
            "orphan-goal unreferenced", "unreferenced");
        Assert.Equal(gone.Root, Assert.Single(result.ReclaimedRoots));
        Assert.Empty(result.Failures);
    }

    private (RootMeasurement Gone, RootMeasurement Live) CreateRoots() =>
        (CreateRoot(GoneGoal, ownerPid: 101), CreateRoot(LiveGoal, ownerPid: 102));

    private RootMeasurement CreateRoot(GoalId goal, int ownerPid)
    {
        var environment = DotnetBuildEnvironmentManager.CreateAttempt(
            goal, "acceptance", storageRoot: Storage, repositoryRoot: Repository);
        var path = environment.LeaseMetadataPath!;
        var lease = JsonNode.Parse(File.ReadAllText(path))!;
        lease["ownerProcessId"] = ownerPid;
        lease["lastUsedAt"] = _now.AddDays(-20);
        File.WriteAllText(path, lease.ToJsonString());
        File.WriteAllBytes(Path.Combine(environment.RootPath, "payload"), new byte[ownerPid]);
        var files = Directory.GetFiles(environment.RootPath, "*", SearchOption.AllDirectories);
        return new(environment.RootPath, ownerPid, files.LongLength, files.Sum(file => new FileInfo(file).Length));
    }

    private static TerminalBuildRootOwnerInspection InspectOwner(int pid, DateTimeOffset? recordedStart) =>
        TerminalBuildRootOwnerIdentity.Inspect(pid, recordedStart, (ownerPid, _) => ownerPid switch
        {
            101 => new(TerminalBuildRootOwnerIdentity.ProcessState.Absent, Detail: "does not exist"),
            102 => new(TerminalBuildRootOwnerIdentity.ProcessState.Running, recordedStart),
            _ => throw new ArgumentOutOfRangeException(nameof(ownerPid))
        });

    private static void AssertTargets(IReadOnlyList<BuildRootReclaimTarget> targets,
        RootMeasurement gone, RootMeasurement live, string actor, string policy, string reclaimReason)
    {
        Assert.Equal(2, targets.Count);
        AssertTarget(Assert.Single(targets, target => target.Root == gone.Root), gone,
            actor, policy, BuildRootReclaimOutcome.Reclaimed, reclaimReason, "does not exist");
        AssertTarget(Assert.Single(targets, target => target.Root == live.Root), live,
            actor, policy, BuildRootReclaimOutcome.Kept, "owner-live", "start time matches");
        Assert.False(Directory.Exists(gone.Root));
        Assert.True(Directory.Exists(live.Root));
    }

    private static void AssertTarget(BuildRootReclaimTarget target, RootMeasurement expected, string actor,
        string policy, BuildRootReclaimOutcome outcome, string reason, string observation)
    {
        Assert.Equal(actor, target.Actor);
        Assert.StartsWith($"owner pid={expected.OwnerPid} ", target.OwnershipObservation);
        Assert.Contains(observation, target.OwnershipObservation);
        Assert.Equal(policy, target.Policy);
        Assert.Equal(outcome, target.Outcome);
        Assert.Equal(reason, target.Reason);
        Assert.True(expected.Files > 0);
        Assert.Equal(expected.Files, target.FileCount);
        Assert.Equal(expected.Bytes, target.ByteCount);
    }

    private OwnedRunRootRegistry Registry()
    {
        StateDbMigrations.EnsureUpToDate(Db);
        return new OwnedRunRootRegistry(Db);
    }

    private sealed record RootMeasurement(string Root, int OwnerPid, long Files, long Bytes);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    public void Dispose() => Directory.Delete(_temp, recursive: true);
}
