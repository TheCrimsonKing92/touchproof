using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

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
}
