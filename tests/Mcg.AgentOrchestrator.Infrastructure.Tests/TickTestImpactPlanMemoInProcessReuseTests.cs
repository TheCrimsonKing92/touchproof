using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each fixture owns its repository and child environment, and launch observations are scoped.
public sealed class TickTestImpactPlanMemoInProcessReuseTests
{
    [Theory]
    [InlineData("clean")]
    [InlineData("generated-ignored-source")]
    [InlineData("linked-worktree-clean")]
    public void CanReuse_AcceptedColdScan_LaunchesNoGit(string scenario)
    {
        using var fixture = CreateFixture();
        var candidate = Arrange(fixture, scenario);
        var previousObserver = GitCli.StartedInfoObserver;
        var actualStarts = 0;
        GitCli.StartedInfoObserver = start =>
        {
            actualStarts++;
            previousObserver?.Invoke(start);
        };
        try
        {
            var declines = WorktreeChangeSetScanner.ThreadFallbackCount;
            var (reusable, launches) = FixtureGitLaunchBudget.Measure(scenario,
                () => TickTestImpactPlanMemo.CanReuse(candidate, [], fixture.ReadEnvironment));

            Assert.True(reusable);
            Assert.Equal(declines, WorktreeChangeSetScanner.ThreadFallbackCount);
            Assert.Equal(0, launches.Total);
            Assert.Equal(0, actualStarts);
        }
        finally
        {
            GitCli.StartedInfoObserver = previousObserver;
        }
    }

    [Theory]
    [InlineData("clean", null, true)]
    [InlineData("tracked-modified", null, false)]
    [InlineData("untracked-file", null, false)]
    [InlineData("ignored-source-cs", null, false)]
    [InlineData("ignored-csproj", null, false)]
    [InlineData("ignored-changed-path", "IGNORED\\settings.json", false)]
    [InlineData("artifact-only", null, true)]
    [InlineData("ignored-changed-directory", "IGNORED", false)]
    [InlineData("generated-ignored-source", "src/App/obj/Debug/Gen.g.cs", false)]
    [InlineData("head-mismatch", null, false)]
    public void CanReuse_AcceptedScan_AgreesWithLegacyGit(string scenario, string? changedPath, bool expected)
    {
        using var fixture = CreateFixture();
        var candidate = Arrange(fixture, scenario);
        string[] changedPaths = changedPath is null ? [] : [changedPath];
        var declines = WorktreeChangeSetScanner.ThreadFallbackCount;

        var reusable = TickTestImpactPlanMemo.CanReuse(candidate, changedPaths, fixture.ReadEnvironment);

        Assert.True(declines == WorktreeChangeSetScanner.ThreadFallbackCount, WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Equal(expected, LegacyCanReuse(fixture, candidate, changedPaths));
        Assert.Equal(expected, reusable);
    }

    [Theory]
    [InlineData("clean", true)]
    [InlineData("tracked-modified", false)]
    [InlineData("ignored-source-cs", false)]
    [InlineData("moved-head", false)]
    public void CanReuse_LinkedWorktreeWithRemoteAndUpstream_AgreesWithGitWithoutLaunchingIt(
        string scenario, bool expected)
    {
        using var fixture = CreateFixture();
        UseLinkedWorktreeWithConfigExtension(fixture);
        var candidate = Arrange(fixture, scenario == "moved-head" ? "clean" : scenario);
        if (scenario == "moved-head")
        {
            Write(fixture.Repo, "moved-head.txt");
            fixture.Git("add", "moved-head.txt");
            fixture.Git("commit", "-m", "move linked HEAD");
        }

        var previousObserver = GitCli.StartedInfoObserver;
        var actualStarts = 0;
        GitCli.StartedInfoObserver = start =>
        {
            actualStarts++;
            previousObserver?.Invoke(start);
        };
        bool reusable;
        FixtureGitLaunchBudget.Launches launches;
        try
        {
            (reusable, launches) = FixtureGitLaunchBudget.Measure(scenario, () =>
            {
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Assert.True(PlanMemoWorktreeInspector.TryInspect(candidate.WorktreePath, paths,
                    fixture.ReadEnvironment, out _, out var reason, out _), reason);
                return TickTestImpactPlanMemo.CanReuse(candidate, [], fixture.ReadEnvironment);
            });
        }
        finally
        {
            GitCli.StartedInfoObserver = previousObserver;
        }

        Assert.Equal(0, launches.Total);
        Assert.Equal(0, actualStarts);
        Assert.Empty(launches.Git.PlanMemoDeclines);
        Assert.Equal(expected, LegacyCanReuse(fixture, candidate, []));
        Assert.Equal(expected, reusable);
    }

    [Fact]
    public void CanReuse_LinkedWorktreeWithConfigFile_StillUsesGitFallback()
    {
        using var fixture = CreateFixture();
        UseLinkedWorktreeWithConfigExtension(fixture);
        var candidate = Arrange(fixture, "clean");
        fixture.Git("config", "--worktree", "core.filemode", "false");

        var (reusable, launches) = FixtureGitLaunchBudget.Measure("worktree config overrides",
            () => TickTestImpactPlanMemo.CanReuse(candidate, [], fixture.ReadEnvironment));

        Assert.Contains("configuration sources", WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Equal(1, launches.Count("status"));
        Assert.True(LegacyCanReuse(fixture, candidate, []));
        Assert.True(reusable);
    }

    [Fact]
    public void CanReuse_LinkedWorktreeWithNonAsciiBranch_RecordsDeclineAndUsesGit()
    {
        using var fixture = CreateFixture();
        UseLinkedWorktreeWithConfigExtension(fixture);
        var candidate = Arrange(fixture, "clean");
        Assert.True(PlanMemoWorktreeInspector.TryInspect(fixture.Repo, [], fixture.ReadEnvironment, out _, out var reason, out _), reason);
        fixture.Git("branch", "-m", "caf\u00e9");
        Assert.True(LegacyCanReuse(fixture, candidate, []));

        var (reusable, launches) = FixtureGitLaunchBudget.Measure("non-ASCII branch",
            () => TickTestImpactPlanMemo.CanReuse(candidate, [], fixture.ReadEnvironment));

        Assert.True(reusable);
        Assert.Equal(1, launches.Count("status"));
        var decline = Assert.Single(launches.Git.PlanMemoDeclines);
        Assert.StartsWith("scanner:", decline.Key);
        Assert.EndsWith(": HEAD tree identity or object format", decline.Key);
        Assert.Equal(1, decline.Value);
    }

    [Fact]
    public void TryInspect_Sha256Worktree_DeclinesOnObjectFormat()
    {
        using var fixture = new WorktreeTreeDigestFixture(objectFormat: "sha256");
        UseLinkedWorktreeWithConfigExtension(fixture);

        Assert.False(PlanMemoWorktreeInspector.TryInspect(fixture.Repo, [],
            fixture.ReadEnvironment, out _, out var reason, out _));
        Assert.Contains("repository extension", reason);
    }

    [Theory]
    [InlineData("generated-ignored-source", true, true)]
    [InlineData("ignored-source-cs", false, true)]
    [InlineData("tracked-modified", false, false)]
    public void CanReuse_UnsupportedIgnorePattern_UsesCountedGitFallback(
        string scenario, bool expected, bool listsIgnoredFiles)
    {
        using var fixture = CreateFixture();
        var candidate = Arrange(fixture, scenario);
        Write(fixture.Repo, ".git/info/exclude", "[[:alpha:]].tmp\n");
        var declines = WorktreeChangeSetScanner.ThreadFallbackCount;

        var (reusable, launches) = FixtureGitLaunchBudget.Measure(scenario,
            () => TickTestImpactPlanMemo.CanReuse(candidate, [], fixture.ReadEnvironment));

        Assert.Equal(declines + 1, WorktreeChangeSetScanner.ThreadFallbackCount);
        Assert.Contains("ignore pattern", WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Equal(expected, LegacyCanReuse(fixture, candidate, []));
        Assert.Equal(expected, reusable);
        Assert.Equal(1, launches.Count("status"));
        Assert.Equal(listsIgnoredFiles ? 1 : 0, launches.Count("--icase-pathspecs"));
        Assert.Equal(listsIgnoredFiles ? 2 : 1, launches.Total);
    }

    [Fact]
    public void CanReuse_StagedChange_DeclinesWithoutLaunchingLsTree()
    {
        using var fixture = CreateFixture();
        var candidate = Arrange(fixture, "tracked-modified");
        fixture.Git("add", "tracked.txt");
        var declines = WorktreeChangeSetScanner.ThreadFallbackCount;

        var (reusable, launches) = FixtureGitLaunchBudget.Measure("staged-change",
            () => TickTestImpactPlanMemo.CanReuse(candidate, [], fixture.ReadEnvironment));

        Assert.Equal(declines + 1, WorktreeChangeSetScanner.ThreadFallbackCount);
        Assert.False(LegacyCanReuse(fixture, candidate, []));
        Assert.False(reusable);
        Assert.Equal(1, launches.Count("status"));
        Assert.Equal(1, launches.Total);
    }

    [Fact]
    public void CanReuse_DeadlineDeclinesWithoutStatusFallback()
    {
        using var fixture = CreateFixture();
        var candidate = Arrange(fixture, "clean");
        Assert.True(TickTestImpactPlanMemo.CanReuse(candidate, [], fixture.ReadEnvironment));
        using var deadline = WorktreeScanDeadline.UseFactory((root, site) =>
            root == fixture.Repo && site == nameof(PlanMemoWorktreeInspector)
                ? WorktreeChangeSetScannerDeadlineTests.DeadlineAfter(0) : null);

        var (reusable, launches) = FixtureGitLaunchBudget.Measure("scan deadline",
            () => TickTestImpactPlanMemo.CanReuse(candidate, [], fixture.ReadEnvironment));

        Assert.False(reusable);
        Assert.EndsWith(": scan-deadline", Assert.Single(launches.Git.PlanMemoDeclines).Key);
        Assert.Equal(0, launches.Count("status"));
    }

    private static WorktreeTreeDigestFixture CreateFixture()
    {
        var fixture = new WorktreeTreeDigestFixture();
        try
        {
            File.AppendAllText(Path.Combine(fixture.Repo, ".gitignore"), "**/obj/\n");
            // Give every row a distinct HEAD tree so another test cannot warm its listing.
            Write(fixture.Repo, "memo-fixture.txt", Path.GetFileName(fixture.Root));
            fixture.Git("add", "-A");
            fixture.Git("commit", "-m", "configure planning inputs");
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    private static void UseLinkedWorktreeWithConfigExtension(WorktreeTreeDigestFixture fixture)
    {
        fixture.Git("config", "--local", "extensions.worktreeConfig", "true");
        fixture.Git("remote", "add", "origin", "https://example.test/repo.git");
        var linked = Path.Combine(fixture.Root, "linked");
        fixture.Git("worktree", "add", "-b", "goal-fixture", linked);
        fixture.Repo = linked;
        fixture.Git("config", "--local", "branch.goal-fixture.remote", "origin");
        fixture.Git("config", "--local", "branch.goal-fixture.merge", "refs/heads/fixture-main");
        fixture.Git("config", "--local", "branch.goal-fixture.vscode-merge-base", "origin/fixture-main");
    }

    private static TickTestImpactPlanMemo.Candidate Arrange(WorktreeTreeDigestFixture fixture, string scenario)
    {
        var head = fixture.Git("rev-parse", "HEAD").Trim();
        var root = fixture.Repo;
        switch (scenario)
        {
            case "clean":
            case "head-mismatch":
                break;
            case "linked-worktree-clean":
                root = Path.Combine(fixture.Root, "linked");
                fixture.Git("worktree", "add", "--detach", root, head);
                break;
            case "generated-ignored-source":
                Write(root, "src/App/obj/Debug/Gen.g.cs");
                Write(root, "src/App/obj/.gitignore", "[[:alpha:]].tmp\n");
                break;
            case "tracked-modified":
                Write(root, "tracked.txt", "different tracked contents\n");
                break;
            case "untracked-file":
                Write(root, "untracked.txt");
                break;
            case "ignored-source-cs":
                Write(root, "ignored/Inputs.CS");
                break;
            case "ignored-csproj":
                Write(root, "ignored/Inputs.CSPROJ");
                break;
            case "ignored-changed-path":
            case "ignored-changed-directory":
                Write(root, "ignored/settings.json");
                break;
            case "artifact-only":
                Write(root, ".orchestrator-handoff.md");
                Write(root, "WORKER_RESULT.md");
                Write(root, "src/App/bin/Debug/x.dll");
                Write(root, "src/App/bin/Gen.cs");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown fixture scenario");
        }
        return new(root, scenario == "head-mismatch" ? new string('0', head.Length) : head, head, head);
    }

    private static bool LegacyCanReuse(WorktreeTreeDigestFixture fixture, TickTestImpactPlanMemo.Candidate candidate,
        string[] paths)
    {
        var status = fixture.Git("status", "--porcelain=v1", "--untracked-files=all");
        if (GitCli.ParseCommitWorthyStatusPaths(status).Length > 0)
            return false;

        var changedPaths = paths.Select(path => path.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ignored = fixture.Git(["--icase-pathspecs", "ls-files", "--others", "--ignored", "--exclude-standard",
            "-z", "--", "*.cs", "*.csproj", .. changedPaths.Select(path => $":(literal){path}")]);
        return !TickTestImpactPlanMemo.HasIgnoredPlanningInputs(fixture.Repo, ignored, changedPaths) &&
            string.Equals(fixture.Git("rev-parse", "HEAD").Trim(), candidate.Head, StringComparison.Ordinal);
    }

    private static void Write(string root, string path, string content = "fixture\n")
    {
        var fullPath = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }
}
