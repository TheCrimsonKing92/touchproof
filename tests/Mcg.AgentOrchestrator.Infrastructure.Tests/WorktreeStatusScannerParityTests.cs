using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Each row owns its repository and observes launches on its own thread.
public sealed class WorktreeStatusScannerParityTests
{
    public enum Site
    {
        TreeDigest, BuildFacts, GitContext, Committer, Dispatcher, GateUntracked,
        CandidateIdentity, DispatchSurface, FastForward, RootGuard, Additive
    }

    public enum Scenario { Clean, Modified, Staged, Untracked, Ignored, Deleted, RacyClean }

    public static TheoryData<Site, Scenario> Cases()
    {
        var rows = new TheoryData<Site, Scenario>();
        foreach (var site in Enum.GetValues<Site>())
            foreach (var scenario in Enum.GetValues<Scenario>())
                rows.Add(site, scenario);
        return rows;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void RoutedStatus_MatchesOriginalGit(Site site, Scenario scenario) => Verify(site, scenario, force: false);

    internal static void Verify(Site site, Scenario scenario, bool force)
    {
        using var fixture = new WorktreeTreeDigestFixture();
        fixture.Git("config", "core.autocrlf", "true");
        var baseCheckout = fixture.Repo;
        string? advanced = null;
        if (site == Site.FastForward)
        {
            var worktree = Path.Combine(fixture.Root, "candidate");
            // Keep the seed files LF in the linked checkout while testing status with autocrlf enabled.
            fixture.Git("-c", "core.autocrlf=false", "worktree", "add", "-b", "candidate", worktree);
            fixture.Git("commit", "--allow-empty", "-m", "advance base");
            advanced = fixture.Git("rev-parse", "HEAD").Trim();
            fixture.Repo = worktree;
        }
        var head = fixture.Git("rev-parse", "HEAD").Trim();

        var tracked = Path.Combine(fixture.Repo, "tracked.txt");
        switch (scenario)
        {
            case Scenario.Modified: File.WriteAllText(tracked, "modified\n"); break;
            case Scenario.Staged:
                File.WriteAllText(tracked, "staged\n");
                fixture.Git("add", "tracked.txt");
                break;
            case Scenario.Untracked:
                Directory.CreateDirectory(Path.Combine(fixture.Repo, "untracked"));
                File.WriteAllText(Path.Combine(fixture.Repo, "untracked", "probe.txt"), "untracked\n");
                break;
            case Scenario.Ignored:
                Directory.CreateDirectory(Path.Combine(fixture.Repo, "ignored"));
                File.WriteAllText(Path.Combine(fixture.Repo, "ignored", "probe.txt"), "ignored\n");
                break;
            case Scenario.Deleted: File.Delete(tracked); break;
            case Scenario.RacyClean:
                File.WriteAllText(tracked, File.ReadAllText(tracked));
                var indexTime = File.GetLastWriteTimeUtc(Path.Combine(fixture.Repo, ".git", "index"));
                if (site == Site.FastForward)
                    indexTime = File.GetLastWriteTimeUtc(Path.Combine(baseCheckout, ".git", "worktrees", "candidate", "index"));
                File.SetLastWriteTimeUtc(tracked, indexTime.AddTicks(-(indexTime.Ticks % TimeSpan.TicksPerSecond)));
                Assert.Equal(indexTime.Ticks / TimeSpan.TicksPerSecond,
                    File.GetLastWriteTimeUtc(tracked).Ticks / TimeSpan.TicksPerSecond);
                break;
        }
        if (force)
            File.WriteAllText(Path.Combine(fixture.Repo, "fallback-probe.txt"), "untracked\n");

        var arguments = StatusArguments(site);
        var expected = fixture.Git(arguments);
        var diffPaths = site == Site.BuildFacts
            ? fixture.Git("diff", "--name-only", "-z", "--no-renames", head, "--").Split('\0', StringSplitOptions.RemoveEmptyEntries)
            : [];
        var launches = new List<string[]>();
        var previousSetup = GitCli.StartInfoObserver;
        var previousStarted = GitCli.StartedInfoObserver;
        void Capture(ProcessStartInfo start)
        {
            var command = start.ArgumentList.Skip(GitCli.HardeningArguments.Count).ToArray();
            if (command is ["status", ..]) launches.Add(command);
        }
        GitCli.StartInfoObserver = start =>
        {
            previousSetup?.Invoke(start);
            if (site == Site.TreeDigest) Capture(start);
        };
        GitCli.StartedInfoObserver = start =>
        {
            previousStarted?.Invoke(start);
            if (site != Site.TreeDigest) Capture(start);
        };
        var before = WorktreeChangeSetScanner.ThreadFallbackCount;
        try
        {
            using var decline = force ? WorktreeChangeSetScanner.ForceDecline("forced test decline") : null;
            VerifyResult(site, fixture, expected, diffPaths, head, baseCheckout, advanced, force);
        }
        finally
        {
            GitCli.StartInfoObserver = previousSetup;
            GitCli.StartedInfoObserver = previousStarted;
        }

        Assert.True(WorktreeChangeSetScanner.ThreadFallbackCount == before + (force ? 1 : 0),
            WorktreeChangeSetScanner.LastDeclineReason);
        if (force)
        {
            Assert.Contains("forced test decline", WorktreeChangeSetScanner.LastDeclineReason);
            Assert.Equal(arguments, Assert.Single(launches));
        }
        else
        {
            Assert.Empty(launches);
        }
    }

    private static string[] StatusArguments(Site site) => site switch
    {
        Site.TreeDigest => ["status", "--porcelain=v2", "-z", "--untracked-files=all", "--ignore-submodules=none"],
        Site.BuildFacts => ["status", "--porcelain=v2", "-z", "--no-renames", "--untracked-files=all", "--no-show-stash"],
        Site.GitContext => ["status", "--short"],
        Site.Committer or Site.DispatchSurface => ["status", "--short", "--untracked-files=all"],
        Site.GateUntracked or Site.Additive => ["status", "--porcelain=v1", "-z", "--untracked-files=all"],
        Site.RootGuard => ["status", "--porcelain=v1", "-z", "--untracked-files=no"],
        _ => ["status", "--porcelain=v1", "--untracked-files=all"],
    };

    private static void VerifyResult(Site site, WorktreeTreeDigestFixture fixture, string expected, string[] diffPaths,
        string head, string baseCheckout, string? advanced, bool force)
    {
        var root = fixture.Repo;
        switch (site)
        {
            case Site.TreeDigest:
                var clean = WorktreeCleanTreeFastPath.TryMatchClean(root, fixture.ReadEnvironment, WorktreeTreeDigest.Run,
                    WorktreeCleanTreeFastPath.HeadTreeResolver, out var tree, out var fallback, out var changes);
                Assert.Equal(expected.Length == 0, clean);
                if (clean) Assert.Equal(fixture.Git("rev-parse", "HEAD^{tree}").Trim(), tree);
                else if (force)
                {
                    Assert.Equal(expected, fallback);
                    Assert.Null(changes);
                }
                else
                {
                    Assert.Null(fallback);
                    Assert.NotNull(changes);
                    Assert.Equal(V2Paths(expected).Order(StringComparer.Ordinal), changes.Touched.Keys.Order(StringComparer.Ordinal));
                }
                break;
            case Site.BuildFacts:
                var records = expected.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                var tracked = records.Where(record => record.StartsWith("1 ", StringComparison.Ordinal))
                    .Select(record => record.Split(' ', 9)).ToArray();
                var paths = diffPaths.Concat(tracked.Where(fields => fields[1][1] != '.').Select(fields => fields[8]))
                    .Concat(tracked.Where(fields => fields[1][0] != '.').Select(fields => fields[8]))
                    .Concat(records.Where(record => record.StartsWith("? ", StringComparison.Ordinal)).Select(record => record[2..]));
                Assert.Equal(paths, WorkerBuildRepositoryFacts.ReadChangedPaths(root, head));
                break;
            case Site.GitContext:
                Assert.True(WorkerGitContext.TryRunGit(root, ["status", "--short"], out var output,
                    out _, requireComplete: true, scanStatus: true));
                Assert.Equal(expected, output);
                break;
            case Site.Committer:
                var committer = new DispatchWorktreeCommitter(fileExists: path => File.Exists(path) || Directory.Exists(path));
                var observation = committer.InspectGoalWorktree(root, GoalId.New(), DateTimeOffset.UtcNow.AddMinutes(1),
                    expectedBranch: "fixture-main");
                Assert.True(observation.IsAvailable);
                Assert.Equal(DispatchWorktreeCommitter.ComputeDirtyStateHash(expected), observation.Evidence.DirtyStateHash);
                Assert.Equal(GitCli.ParseCommitWorthyStatusPaths(expected), observation.Evidence.DirtyPaths);
                break;
            case Site.Dispatcher:
                var findings = new List<string>();
                WorkerProfileDispatcher.AddWorktreeCleanlinessFinding(findings, new(TaskId.New(), "Probe", AgentRole.Developer), root);
                if (expected.Length == 0) Assert.Equal("ok: worktree clean before dispatch", Assert.Single(findings));
                else Assert.Contains($"paths=[{string.Join(", ", GitCli.ParseCommitWorthyStatusPaths(expected))}]", Assert.Single(findings));
                break;
            case Site.GateUntracked:
                var untracked = expected.Split('\0').Where(entry => entry.StartsWith("?? ", StringComparison.Ordinal))
                    .Select(entry => entry[3..]).Order(StringComparer.Ordinal);
                Assert.Equal(untracked, GoalAcceptanceVerifier.ReadGateUntrackedPaths(root)!.Order(StringComparer.Ordinal));
                break;
            case Site.CandidateIdentity:
                Assert.False(GoalWorktrees.TryComputeCandidateIdentity(root, "fixture-main", out _, out var reason));
                Assert.Equal(expected.Length == 0 ? "empty-change" : "dirty-worktree", reason);
                break;
            case Site.DispatchSurface:
                var state = DispatchStateSurface.InspectWorktree(root, dispatchedAt: null, inspectGit: true);
                Assert.Null(state.Error);
                Assert.Equal(expected.Length != 0, state.IsDirty);
                Assert.Equal(GitCli.FilterCommitWorthyStatus(expected)
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), state.StatusEntries);
                break;
            case Site.FastForward:
                GoalWorktrees.FastForwardToBaseIfStale(baseCheckout, root, "fixture-main");
                Assert.Equal(expected.Length == 0 ? advanced : head, fixture.Git("rev-parse", "HEAD").Trim());
                break;
            case Site.RootGuard:
                var changesResult = RootCheckoutLandingGuard.ReadTrackedChanges(GitCli.Run, root);
                Assert.True(changesResult.Succeeded, changesResult.Failure);
                Assert.Equal(expected.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(entry => entry[3..]), changesResult.Paths);
                break;
            case Site.Additive:
                Assert.Equal(expected.Length == 0, GoalWorktrees.IsAdditiveCheckoutClean(root, "fixture-main", head));
                break;
        }
    }

    private static IEnumerable<string> V2Paths(string status) =>
        status.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(record =>
            record.StartsWith("? ", StringComparison.Ordinal) ? record[2..] : record.Split(' ', 9)[^1]);
}
