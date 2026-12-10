using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Site = WorktreeStatusScannerParityTests.Site;
using Scenario = WorktreeStatusScannerParityTests.Scenario;

// Each row owns its repository and observes launches on its own thread.
public sealed class WorktreeStatusScannerDeclineFallbackTests
{
    public static TheoryData<Site> Cases()
    {
        var rows = new TheoryData<Site>();
        foreach (var site in Enum.GetValues<Site>()) rows.Add(site);
        return rows;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ForcedDecline_UsesOriginalStatusResult(Site site) =>
        WorktreeStatusScannerParityTests.Verify(site, Scenario.Modified, force: true);

    [Theory]
    [InlineData(Site.BuildFacts, "WorkerBuildRepositoryFacts.Git")]
    [InlineData(Site.GitContext, "WorkerGitContext.TryRunGit")]
    [InlineData(Site.Dispatcher, "WorkerProfileDispatcher.AddWorktreeCleanlinessFinding")]
    [InlineData(Site.GateUntracked, "GoalAcceptanceVerifier.ReadGateUntrackedPaths")]
    [InlineData(Site.DispatchSurface, "DispatchStateSurface.InspectWorktree")]
    [InlineData(Site.RootGuard, "RootCheckoutLandingGuard.ReadTrackedChanges")]
    [InlineData(Site.Additive, "GoalWorktrees.RunAdditiveGit")]
    public void ExpiredScanReportsUnavailableWithoutStatusFallback(Site site, string scanSite)
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var root = fixture.Repo;
        var head = fixture.Git("rev-parse", "HEAD").Trim();
        var observedDeadline = false;
        using var deadline = WorktreeScanDeadline.UseFactory((worktree, scanner) =>
        {
            if (worktree != root || scanner != scanSite)
                return null;
            observedDeadline = true;
            return WorktreeChangeSetScannerDeadlineTests.DeadlineAfter(0);
        });
        var statusStarted = false;
        using var observer = FixtureGitLaunchBudget.ObserveThreadStarts(start =>
        {
            if (start.WorkingDirectory == root &&
                start.ArgumentList.Skip(GitCli.HardeningArguments.Count).FirstOrDefault() == "status")
                statusStarted = true;
        });

        const string detail = "scan-deadline; entries=0; elapsed_ms=60000";
        switch (site)
        {
            case Site.BuildFacts:
                var failure = Assert.Throws<CompletionBuildScanDeadlineException>(() =>
                    WorkerBuildRepositoryFacts.ReadChangedPaths(root, head));
                Assert.Equal(new WorktreeScanDeadlineFailure(0, 60_000), failure.Failure);
                break;
            case Site.GitContext:
                Assert.False(WorkerGitContext.TryRunGit(root, ["status", "--short"], out var output, scanStatus: true));
                Assert.Empty(output);
                break;
            case Site.Dispatcher:
                var inspection = GitCli.InspectWorktreeStatus(root, scanSite);
                Assert.False(inspection.Succeeded);
                Assert.Equal(detail, inspection.Error);
                break;
            case Site.GateUntracked:
                Assert.Null(GoalAcceptanceVerifier.ReadGateUntrackedPaths(root));
                break;
            case Site.DispatchSurface:
                var state = DispatchStateSurface.InspectWorktree(root, null, inspectGit: true);
                Assert.Null(state.IsDirty);
                Assert.Equal(detail, state.Error);
                break;
            case Site.RootGuard:
                var changes = RootCheckoutLandingGuard.ReadTrackedChanges(GitCli.Run, root);
                Assert.False(changes.Succeeded);
                Assert.Equal(detail, changes.Failure);
                break;
            case Site.Additive:
                Assert.False(GoalWorktrees.IsAdditiveCheckoutClean(root, "fixture-main", head));
                break;
        }

        Assert.True(observedDeadline);
        Assert.False(statusStarted);
        Assert.True(InfrastructureTestSupport.RunFixtureGit(root, ["status", "--short"]).Succeeded);
        Assert.True(statusStarted);
    }

    [Fact]
    public void TestImpactKeepsTrackedDiffWithoutRetryingExpiredStatusScan()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var root = fixture.Repo;
        File.AppendAllText(Path.Combine(root, "tracked.txt"), "changed\n");
        File.WriteAllText(Path.Combine(root, "untracked.txt"), "new\n");
        var scans = 0;
        using var deadline = WorktreeScanDeadline.UseFactory((worktree, site) =>
        {
            if (worktree != root || site != "WorkerGitContext.TryRunGit")
                return null;
            scans++;
            return WorktreeChangeSetScannerDeadlineTests.DeadlineAfter(0);
        });
        var statusStarted = false;
        using var observer = FixtureGitLaunchBudget.ObserveThreadStarts(start =>
        {
            if (start.WorkingDirectory == root &&
                start.ArgumentList.Skip(GitCli.HardeningArguments.Count).FirstOrDefault() == "status")
                statusStarted = true;
        });

        var paths = new WorkerGitContext().ReadChangedFilesForTestImpact(root);

        Assert.Equal(1, scans);
        Assert.False(statusStarted);
        Assert.Equal(new[] { "tracked.txt" }, paths);
    }

    [Fact]
    public void CandidateIdentityReportsExpiredStatusScanWithItsDetails()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var root = fixture.Repo;
        const string scanSite = "GoalWorktrees.TryComputeCandidateIdentity";
        using var deadline = WorktreeScanDeadline.UseFactory((worktree, site) =>
            worktree == root && site == scanSite ? WorktreeChangeSetScannerDeadlineTests.DeadlineAfter(0) : null);
        var statusStarted = false;
        using var observer = FixtureGitLaunchBudget.ObserveThreadStarts(start =>
        {
            if (start.WorkingDirectory == root &&
                start.ArgumentList.Skip(GitCli.HardeningArguments.Count).FirstOrDefault() == "status")
                statusStarted = true;
        });

        Assert.False(GoalWorktrees.TryComputeCandidateIdentity(root, "fixture-main", out var identity, out var reason));
        Assert.Null(identity);
        Assert.Equal("scan-deadline; entries=0; elapsed_ms=60000", reason);
        Assert.False(statusStarted);
    }

    [Theory]
    [InlineData('\u007f', true, @"\177")]
    [InlineData('\u007f', false, @"\177")]
    [InlineData('\u0001', true, @"\001")]
    [InlineData('\u0001', false, @"\001")]
    public void ControlCharacterPath_DeclinesAndUsesQuotedGitStatus(char control, bool tracked, string escape)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), "Requires a scanner-supported OS.");
        Assert.SkipWhen(Path.GetInvalidFileNameChars().Contains(control),
            $"This platform disallows U+{(int)control:X4} in filenames.");

        using var fixture = new WorktreeTreeDigestFixture();
        var name = $"control{control}.txt";
        var path = Path.Combine(fixture.Repo, name);
        File.WriteAllText(path, "initial\n");
        if (tracked)
        {
            fixture.Git("add", "--", name);
            fixture.Git("commit", "-m", "track control-character path");
            File.WriteAllText(path, "modified content\n");
        }

        string[] arguments = ["status", "--short"];
        var expected = fixture.Git(arguments);
        var statusPrefix = tracked ? " M" : "??";
        Assert.Equal($"{statusPrefix} \"control{escape}.txt\"\n", expected);

        var launches = new List<string[]>();
        var previous = GitCli.StartedInfoObserver;
        GitCli.StartedInfoObserver = start =>
        {
            previous?.Invoke(start);
            var command = start.ArgumentList.Skip(GitCli.HardeningArguments.Count).ToArray();
            if (command is ["status", ..]) launches.Add(command);
        };
        var before = WorktreeChangeSetScanner.ThreadFallbackCount;
        try
        {
            Assert.True(WorkerGitContext.TryRunGit(fixture.Repo, arguments, out var actual,
                out _, requireComplete: true, scanStatus: true));
            Assert.Equal(expected, actual);
        }
        finally
        {
            GitCli.StartedInfoObserver = previous;
        }

        var reason = tracked ? "unsupported tracked path" : "control character in a worktree path";
        Assert.Equal(before + 1, WorktreeChangeSetScanner.ThreadFallbackCount);
        Assert.EndsWith($": {reason}", WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Equal(arguments, Assert.Single(launches));
    }
}
