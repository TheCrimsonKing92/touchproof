using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: fixture repositories, cache scopes, and observers are isolated to each test.
public sealed class WorktreeScanCacheTests
{
    [Fact]
    public void FourCallerReadPathsScanEachWorktreeOnceAndRecordTwoScansSixHits()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var worktrees = new[] { Path.Combine(fixture.Root, "first"), Path.Combine(fixture.Root, "second") };
        foreach (var root in worktrees)
            fixture.Git("worktree", "add", "--detach", root, "HEAD");
        var head = fixture.Git("rev-parse", "HEAD").Trim();
        var headTree = fixture.Git("rev-parse", "HEAD^{tree}").Trim();
        Func<string, string?> environment = fixture.ReadEnvironment;
        var scannedRoots = new List<string>();
        using var scanObserver = WorktreeScanDeadline.UseFactory((root, _) =>
        {
            scannedRoots.Add(root);
            return null;
        });
        var cache = new WorktreeScanCache(_ => false, environment);
        using var scope = cache.Activate();

        foreach (var root in worktrees)
        {
            Assert.True(PlanMemoWorktreeInspector.TryInspect(root, new(StringComparer.OrdinalIgnoreCase),
                environment, out var plan, out var decline, out var planDeadline), decline);
            Assert.Null(planDeadline);
            Assert.Equal(head, plan!.Head);
            Assert.False(plan.IsDirty);

            var dispatch = DispatchStateSurface.InspectWorktree(root, dispatchedAt: null, inspectGit: true);
            Assert.Null(dispatch.Error);
            Assert.False(dispatch.IsDirty);
            Assert.Null(WorktreeChangeSetScanner.LastDeclineReason);

            Assert.True(CandidateManifestIdentityMemo.TryReadTreeWithoutIgnoredPlanningInputs(root, [],
                environment, out var manifestTree, out var manifestDeadline), WorktreeChangeSetScanner.LastDeclineReason);
            Assert.Null(manifestDeadline);
            Assert.Equal(headTree, manifestTree);

            var candidate = GoalWorktrees.InspectCandidateWorktreeStatus(root);
            Assert.True(candidate.Succeeded, candidate.Error);
            Assert.False(candidate.IsDirty);
            Assert.Null(WorktreeChangeSetScanner.LastDeclineReason);
        }

        Assert.Equal(worktrees.Select(WorktreeScanCache.ResolvePhysicalRoot), scannedRoots);
        Assert.Equal(2L, cache.Scans);
        Assert.Equal(6L, cache.CacheHits);
        Assert.Equal("worktree-scan:2:6", cache.Format());
    }

    [Fact]
    public void SharedScanReadsDeadlineClockOncePerEntryBatch()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var ignored = Directory.CreateDirectory(Path.Combine(fixture.Repo, "ignored")).FullName;
        var baselineReads = CountSharedScanClockReads();

        const int extraEntries = 512;
        for (var i = 0; i < extraEntries; i++)
            File.WriteAllText(Path.Combine(ignored, $"entry-{i}.txt"), "ignored\n");

        // Each added ignored file costs one observation recheck. Two batches add two entry samples.
        Assert.Equal(extraEntries + 2, CountSharedScanClockReads() - baselineReads);

        int CountSharedScanClockReads()
        {
            var clock = new WorktreeChangeSetScannerDeadlineTests.ScanClock(int.MaxValue);
            using var deadline = WorktreeScanDeadline.UseFactory((_, _) => new(clock, TimeSpan.FromSeconds(60)));
            var cache = new WorktreeScanCache(_ => false, fixture.ReadEnvironment);
            using var scope = cache.Activate();
            var status = GoalWorktrees.InspectCandidateWorktreeStatus(fixture.Repo);
            Assert.True(status.Succeeded, status.Error);
            Assert.False(status.IsDirty);
            Assert.Null(WorktreeChangeSetScanner.LastDeclineReason);
            Assert.Equal(1L, cache.Scans);
            Assert.True(clock.Reads > 0);
            return clock.Reads;
        }
    }

    [Fact]
    public void RoutedStatusCallersShareOneScanPerTick()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var root = CreateDirtyLinkedWorktree(fixture);
        var normal = ReadDirectStatus(root, WorktreeChangeSetScanner.StatusUntracked.Normal);
        var all = ReadDirectStatus(root, WorktreeChangeSetScanner.StatusUntracked.All);
        var cache = new WorktreeScanCache(_ => false, fixture.ReadEnvironment);
        using var scope = cache.Activate();
        var beforeScans = cache.Scans;
        var beforeHits = cache.CacheHits;
        var launchedCommands = new List<string>();
        using var observer = FixtureGitLaunchBudget.ObserveThreadStarts(start =>
            launchedCommands.Add(start.ArgumentList[GitCli.HardeningArguments.Count]));

        AssertRoutedStatusMatchesDirectScan(root, normal, all);

        Assert.Equal(1L, cache.Scans - beforeScans);
        Assert.Equal(2L, cache.CacheHits - beforeHits);
        Assert.DoesNotContain("status", launchedCommands);
    }

    [Fact]
    public void ReadChangedPathsSharesTickScanAndPreservesPathOrder()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var root = CreateDirtyLinkedWorktree(fixture);
        var baseline = fixture.Git("rev-parse", "HEAD").Trim();
        var launchedCommands = new List<string>();
        using var observer = FixtureGitLaunchBudget.ObserveThreadStarts(start =>
            launchedCommands.Add(start.ArgumentList[GitCli.HardeningArguments.Count]));

        Assert.Null(WorktreeScanCache.Current);
        var direct = WorkerBuildRepositoryFacts.ReadChangedPaths(root, baseline);
        Assert.Equal<string>(["tracked.txt", "tracked.txt", "notes/new.txt"], direct);
        Assert.Equal(["diff"], launchedCommands);
        launchedCommands.Clear();

        var cache = new WorktreeScanCache(_ => false, fixture.ReadEnvironment);
        using var scope = cache.Activate();
        var candidate = GoalWorktrees.InspectCandidateWorktreeStatus(root);
        Assert.True(candidate.Succeeded, candidate.Error);
        Assert.Equal(1L, cache.Scans);
        Assert.Equal(0L, cache.CacheHits);
        Assert.Empty(launchedCommands);
        var scanWallTime = cache.ScanWallTime;
        Assert.True(scanWallTime > TimeSpan.Zero);

        var cached = WorkerBuildRepositoryFacts.ReadChangedPaths(root, baseline);

        Assert.Equal<string>(direct, cached);
        Assert.Equal(1L, cache.Scans);
        Assert.Equal(1L, cache.CacheHits);
        Assert.Equal(scanWallTime, cache.ScanWallTime);
        Assert.Equal(["diff"], launchedCommands);
    }

    [Fact]
    public void RepeatedCanReuseSharesOneScanWithChangedPaths()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var root = Path.Combine(fixture.Root, "candidate");
        fixture.Git("worktree", "add", "--detach", root, "HEAD");
        var head = fixture.Git("rev-parse", "HEAD").Trim();
        var candidate = new TickTestImpactPlanMemo.Candidate(root, head, head, head);
        var cache = new WorktreeScanCache(_ => false, fixture.ReadEnvironment);
        using var scope = cache.Activate();
        var scannedRoots = new List<string>();
        using var scanObserver = WorktreeScanDeadline.UseFactory((directory, _) =>
        {
            scannedRoots.Add(directory);
            return null;
        });
        var launchedCommands = new List<string>();
        using var observer = FixtureGitLaunchBudget.ObserveThreadStarts(start =>
            launchedCommands.Add(start.ArgumentList[GitCli.HardeningArguments.Count]));

        var first = TickTestImpactPlanMemo.CanReuse(candidate, [], fixture.ReadEnvironment);
        Assert.True(first, WorktreeChangeSetScanner.LastDeclineReason);
        for (var i = 0; i < 3; i++)
            Assert.Equal(first, TickTestImpactPlanMemo.CanReuse(candidate, [], fixture.ReadEnvironment));

        Assert.Equal(1L, cache.Scans);
        Assert.Equal(3L, cache.CacheHits);
        Assert.Empty(launchedCommands);

        Assert.Empty(WorkerBuildRepositoryFacts.ReadChangedPaths(root, head));
        Assert.Equal(1L, cache.Scans);
        Assert.Equal(4L, cache.CacheHits);
        Assert.Equal(WorktreeScanCache.ResolvePhysicalRoot(root), Assert.Single(scannedRoots));
        Assert.Equal(["diff"], launchedCommands);
    }

    [Fact]
    public void RunningDispatchRescansCanReuseAndChangedPaths()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var root = fixture.Repo;
        var head = fixture.Git("rev-parse", "HEAD").Trim();
        var candidate = new TickTestImpactPlanMemo.Candidate(root, head, head, head);
        var cache = new WorktreeScanCache(_ => true, fixture.ReadEnvironment);
        using var scope = cache.Activate();
        var launchedCommands = new List<string>();
        using var observer = FixtureGitLaunchBudget.ObserveThreadStarts(start =>
            launchedCommands.Add(start.ArgumentList[GitCli.HardeningArguments.Count]));

        AssertCanReuse(true);
        AssertChangedPaths([]);

        var file = Path.Combine(root, "worker.txt");
        File.WriteAllText(file, "worker output\n");
        AssertCanReuse(false);
        AssertChangedPaths(["worker.txt"]);

        File.Delete(file);
        AssertCanReuse(true);
        AssertChangedPaths([]);

        void AssertCanReuse(bool expected)
        {
            var before = cache.Scans;
            Assert.Equal(expected, TickTestImpactPlanMemo.CanReuse(candidate, [], fixture.ReadEnvironment));
            Assert.Equal(before + 1, cache.Scans);
            Assert.Equal(0L, cache.CacheHits);
            Assert.Empty(launchedCommands);
        }

        void AssertChangedPaths(string[] expected)
        {
            var before = cache.Scans;
            Assert.Equal<string>(expected, WorkerBuildRepositoryFacts.ReadChangedPaths(root, head));
            Assert.Equal(before + 1, cache.Scans);
            Assert.Equal(0L, cache.CacheHits);
            Assert.Equal(["diff"], launchedCommands);
            launchedCommands.Clear();
        }
    }

    [Fact]
    public void RoutedStatusCallersWithoutActiveCacheMatchDirectScan()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var root = CreateDirtyLinkedWorktree(fixture);
        Assert.Null(WorktreeScanCache.Current);
        var normal = ReadDirectStatus(root, WorktreeChangeSetScanner.StatusUntracked.Normal);
        var all = ReadDirectStatus(root, WorktreeChangeSetScanner.StatusUntracked.All);

        AssertRoutedStatusMatchesDirectScan(root, normal, all);
    }

    [Fact]
    public void RoutedReadAfterIndexChangeRescans()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var cache = new WorktreeScanCache(_ => false, fixture.ReadEnvironment);
        using var scope = cache.Activate();
        Assert.True(WorkerGitContext.TryRunGit(fixture.Repo, ["status", "--short"], out var before, scanStatus: true));
        Assert.Empty(before);
        Assert.Equal("worktree-scan:1:0", cache.Format());

        File.WriteAllText(Path.Combine(fixture.Repo, "new.txt"), "new content\n");
        var index = Path.Combine(fixture.Repo, ".git", "index");
        var originalWriteTime = File.GetLastWriteTimeUtc(index);
        File.SetLastWriteTimeUtc(index, originalWriteTime.AddMinutes(-1));
        Assert.NotEqual(originalWriteTime, File.GetLastWriteTimeUtc(index));

        Assert.True(WorkerGitContext.TryRunGit(fixture.Repo, ["status", "--short"], out var after, scanStatus: true));
        Assert.Equal("?? new.txt\n", after);
        Assert.Null(WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Equal("worktree-scan:2:0", cache.Format());
    }

    [Fact]
    public void IndexIdentityChangeForcesRescanOnNextRead()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var cache = new WorktreeScanCache(_ => false, fixture.ReadEnvironment);
        using var scope = cache.Activate();
        var before = GoalWorktrees.InspectCandidateWorktreeStatus(fixture.Repo);
        Assert.True(before.Succeeded, before.Error);
        Assert.Empty(before.CommitWorthyPaths);

        File.WriteAllText(Path.Combine(fixture.Repo, "new.txt"), "new content\n");
        var index = Path.Combine(fixture.Repo, ".git", "index");
        var originalWriteTime = File.GetLastWriteTimeUtc(index);
        File.SetLastWriteTimeUtc(index, originalWriteTime.AddMinutes(-1));
        Assert.NotEqual(originalWriteTime, File.GetLastWriteTimeUtc(index));

        var after = GoalWorktrees.InspectCandidateWorktreeStatus(fixture.Repo);
        Assert.True(after.Succeeded, after.Error);
        Assert.Equal("new.txt", Assert.Single(after.CommitWorthyPaths));
        Assert.Null(WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Equal("worktree-scan:2:0", cache.Format());
    }

    [Fact]
    public void RunningDispatchForcesRescanOnEveryRead()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var running = false;
        var cache = new WorktreeScanCache(_ => running, fixture.ReadEnvironment);
        using var scope = cache.Activate();
        var before = DispatchStateSurface.InspectWorktree(fixture.Repo, dispatchedAt: null, inspectGit: true);
        Assert.Null(before.Error);
        Assert.Empty(before.StatusEntries);

        running = true;
        var file = Path.Combine(fixture.Repo, "worker.txt");
        File.WriteAllText(file, "worker output\n");
        var first = DispatchStateSurface.InspectWorktree(fixture.Repo, dispatchedAt: null, inspectGit: true);
        Assert.Null(first.Error);
        Assert.Equal("?? worker.txt", Assert.Single(first.StatusEntries));

        File.Delete(file);
        var second = DispatchStateSurface.InspectWorktree(fixture.Repo, dispatchedAt: null, inspectGit: true);
        Assert.Null(second.Error);
        Assert.Empty(second.StatusEntries);
        Assert.Null(WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Equal("worktree-scan:3:0", cache.Format());

        running = false;
        var stopped = DispatchStateSurface.InspectWorktree(fixture.Repo, dispatchedAt: null, inspectGit: true);
        Assert.Null(stopped.Error);
        Assert.Empty(stopped.StatusEntries);
        Assert.Equal("worktree-scan:3:1", cache.Format());
    }

    [Fact]
    public void SecondTickScansUnchangedWorktreeAgain()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var firstLedger = new ConductorTickStepLedger(() => TimeSpan.Zero, hasRunningDispatch: _ => false);
        WorktreeScanCache firstCache;
        using (firstLedger.Activate())
        {
            firstCache = Assert.IsType<WorktreeScanCache>(WorktreeScanCache.Current);
            var first = GoalWorktrees.InspectCandidateWorktreeStatus(fixture.Repo);
            Assert.True(first.Succeeded, first.Error);
            Assert.Equal("worktree-scan:1:0", firstCache.Format());
        }
        Assert.Null(WorktreeScanCache.Current);

        var secondLedger = new ConductorTickStepLedger(() => TimeSpan.Zero, hasRunningDispatch: _ => false);
        using (secondLedger.Activate())
        {
            var secondCache = Assert.IsType<WorktreeScanCache>(WorktreeScanCache.Current);
            Assert.NotSame(firstCache, secondCache);
            var second = GoalWorktrees.InspectCandidateWorktreeStatus(fixture.Repo);
            Assert.True(second.Succeeded, second.Error);
            Assert.Equal("worktree-scan:1:0", secondCache.Format());
        }
        Assert.Null(WorktreeScanCache.Current);
    }

    private const string StatusBranch = "goal-status";

    private static string CreateDirtyLinkedWorktree(WorktreeTreeDigestFixture fixture)
    {
        var root = Path.Combine(fixture.Root, StatusBranch);
        fixture.Git("worktree", "add", "-b", StatusBranch, root, "HEAD");
        File.WriteAllText(Path.Combine(root, "tracked.txt"), "changed\n");
        Directory.CreateDirectory(Path.Combine(root, "notes"));
        File.WriteAllText(Path.Combine(root, "notes", "new.txt"), "new content\n");
        return root;
    }

    private static string ReadDirectStatus(string root, WorktreeChangeSetScanner.StatusUntracked untracked)
    {
        Assert.True(WorktreeChangeSetScanner.TryReadStatusOutput(root, nameof(WorktreeScanCacheTests), untracked,
            nulDelimited: false, out var status, out var deadline), WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Null(deadline);
        return status.Output;
    }

    private static void AssertRoutedStatusMatchesDirectScan(string root, string normal, string all)
    {
        Assert.Equal(" M tracked.txt\n?? notes/\n", normal);
        Assert.Equal(" M tracked.txt\n?? notes/new.txt\n", all);
        var paths = GitCli.ParseCommitWorthyStatusPaths(all);
        var findings = new List<string>();
        WorkerProfileDispatcher.AddWorktreeCleanlinessFinding(findings,
            new(TaskId.New(), "Check worktree status", AgentRole.Developer), root);
        Assert.Equal($"blocked: worktree has {paths.Length} uncommitted change(s) before dispatch; " +
            $"paths=[{string.Join(", ", paths)}]; commit, stash, or clean the goal workspace first", Assert.Single(findings));

        Assert.True(WorkerGitContext.TryRunGit(root, ["status", "--short"], out var output, scanStatus: true));
        Assert.Equal(normal, output);

        var inspection = new DispatchWorktreeCommitter().InspectGoalWorktree(
            root, GoalId.New(), DateTimeOffset.UnixEpoch, expectedBranch: StatusBranch);
        Assert.True(inspection.IsAvailable, inspection.GitReceipt);
        Assert.False(inspection.Evidence.IsClean);
        Assert.Equal(DispatchWorktreeCommitter.ComputeDirtyStateHash(all), inspection.Evidence.DirtyStateHash);
        Assert.Equal("M tracked.txt | ?? notes/new.txt", inspection.Evidence.StatusShort);
        Assert.Equal(paths, inspection.Evidence.DirtyPaths.ToArray());
    }
}
