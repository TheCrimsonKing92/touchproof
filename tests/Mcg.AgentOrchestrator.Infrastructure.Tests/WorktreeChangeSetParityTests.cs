using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: isolated repositories and synchronous thread-local observations.
public sealed class WorktreeChangeSetParityTests
{
    [Theory]
    [InlineData("clean")]
    [InlineData("modified")]
    [InlineData("added-untracked")]
    [InlineData("removed-tracked")]
    [InlineData("made-executable")]
    [InlineData("root-ignore")]
    [InlineData("nested-ignore")]
    [InlineData("info-exclude")]
    public void TryCompute_SupportedChangeSet_MatchesFourStepDigestWithoutStatus(string shape)
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var tracked = Path.Combine(fixture.Repo, "tracked.txt");
        string? excluded = null;
        switch (shape)
        {
            case "modified": File.WriteAllText(tracked, "modified\n"); break;
            case "added-untracked": File.WriteAllText(Path.Combine(fixture.Repo, "added"), "new\n"); break;
            case "removed-tracked": File.Delete(tracked); break;
            case "made-executable":
                if (OperatingSystem.IsWindows())
                {
                    fixture.Git("update-index", "--chmod=+x", "tracked.txt");
                    Assert.StartsWith("100755 ", fixture.Git("ls-files", "--stage", "tracked.txt"));
                    File.WriteAllText(tracked, "edited after staging the executable bit\n");
                }
                else
                {
                    fixture.Git("config", "core.filemode", "true");
                    File.SetUnixFileMode(tracked, File.GetUnixFileMode(tracked) | UnixFileMode.UserExecute);
                    Assert.Contains("100755", fixture.Git("status", "--porcelain=v2"));
                }
                break;
            case "root-ignore":
                Directory.CreateDirectory(Path.Combine(fixture.Repo, "ignored"));
                excluded = "ignored/secret";
                break;
            case "nested-ignore":
                var nested = Directory.CreateDirectory(Path.Combine(fixture.Repo, "sub"));
                File.WriteAllText(Path.Combine(nested.FullName, ".gitignore"), "/secret.txt\n");
                fixture.Git("add", "-A");
                fixture.Git("commit", "-m", "nested ignore");
                File.WriteAllText(Path.Combine(fixture.Repo, "secret.txt"), "outside the nested rule's scope\n");
                excluded = "sub/secret.txt";
                break;
            case "info-exclude":
                var info = Directory.CreateDirectory(Path.Combine(fixture.Repo, ".git", "info"));
                File.WriteAllText(Path.Combine(info.FullName, "exclude"), "*.local\n");
                excluded = "secret.local";
                break;
        }
        if (excluded is not null)
        {
            File.WriteAllText(Path.Combine(fixture.Repo, excluded), "excluded\n");
            File.WriteAllText(Path.Combine(fixture.Repo, "visible"), "included\n");
            Assert.Equal(excluded, fixture.Git("check-ignore", excluded).Trim());
        }
        var head = fixture.Git("rev-parse", "HEAD^{tree}").Trim();
        var expected = fixture.OriginalDigest();
        Assert.Equal(shape == "clean", expected == "wbc1:git-tree:" + head);
        AssertInProcess(fixture, expected);
    }

    [Theory]
    [InlineData("link-unchanged")]
    [InlineData("link-retargeted")]
    [InlineData("link-replaced-by-file")]
    [InlineData("file-replaced-by-link")]
    [InlineData("link-removed")]
    [InlineData("untracked-link")]
    [InlineData("gitlink-absent")]
    [InlineData("gitlink-empty-directory")]
    public void TryCompute_LinkOrGitlink_MatchesGitWithoutWarmLaunches(string shape)
    {
        using var fixture = new WorktreeTreeDigestFixture();
        fixture.Git("config", "core.symlinks", "true");
        var special = Path.Combine(fixture.Repo, "special");
        switch (shape)
        {
            case "link-unchanged":
            case "link-retargeted":
            case "link-replaced-by-file":
            case "link-removed":
                var targetText = Path.Combine(fixture.Root, "link-target-text");
                File.WriteAllText(targetText, "tracked.txt");
                var blob = fixture.Git("hash-object", "-w", "--", targetText).Trim();
                fixture.Git("update-index", "--add", "--cacheinfo", $"120000,{blob},special");
                fixture.Git("commit", "-m", "tracked link");
                Assert.StartsWith($"120000 blob {blob}", fixture.Git("ls-tree", "HEAD", "--", "special"));

                if (shape == "link-unchanged") CreateLink(special, "tracked.txt");
                if (shape == "link-retargeted")
                {
                    Assert.False(File.Exists(Path.Combine(fixture.Repo, "missing.txt")));
                    CreateLink(special, "missing.txt");
                }
                if (shape == "link-replaced-by-file") File.WriteAllText(special, "replacement\n");
                if (shape == "link-removed") Assert.False(Path.Exists(special));
                break;
            case "file-replaced-by-link":
                Assert.StartsWith("100644 blob ", fixture.Git("ls-tree", "HEAD", "--", "tracked.txt"));
                var tracked = Path.Combine(fixture.Repo, "tracked.txt");
                File.Delete(tracked);
                CreateLink(tracked, "missing.txt");
                break;
            case "untracked-link":
                CreateLink(special, "tracked.txt");
                var ignored = Directory.CreateDirectory(Path.Combine(fixture.Repo, "ignored"));
                CreateLink(Path.Combine(ignored.FullName, "ignored-link"), "missing.txt");
                Assert.Equal("special", fixture.Git("ls-files", "--others", "--exclude-standard").Trim());
                break;
            case "gitlink-absent":
            case "gitlink-empty-directory":
                var commit = fixture.Git("rev-parse", "HEAD").Trim();
                fixture.Git("update-index", "--add", "--cacheinfo", $"160000,{commit},special");
                fixture.Git("commit", "-m", "tracked gitlink");
                Assert.StartsWith($"160000 commit {commit}", fixture.Git("ls-tree", "HEAD", "--", "special"));
                if (shape == "gitlink-empty-directory")
                    Assert.Empty(Directory.CreateDirectory(special).EnumerateFileSystemInfos());
                else
                    Assert.False(Path.Exists(special));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, null);
        }

        var head = fixture.Git("rev-parse", "HEAD^{tree}").Trim();
        var expected = fixture.OriginalDigest();
        Assert.Equal(shape is "link-unchanged" or "gitlink-empty-directory", expected == "wbc1:git-tree:" + head);
        Assert.Equal(expected, fixture.Compute()); // Warm the HEAD listing before measuring.
        var before = WorktreeChangeSetScanner.ThreadFallbackCount;
        var gitlinkEnumerations = 0;
        using var queries = WorktreeChangeSetScanner.ObserveFileSystemQueries(_ => { }, directory =>
        {
            if (directory == special) gitlinkEnumerations++;
        });

        Assert.Equal(expected, fixture.Compute());
        Assert.Empty(fixture.Launches);
        Assert.Equal(before, WorktreeChangeSetScanner.ThreadFallbackCount);
        Assert.Null(WorktreeChangeSetScanner.LastDeclineReason);
        if (OperatingSystem.IsWindows() && shape == "gitlink-empty-directory")
            Assert.Equal(2, gitlinkEnumerations);
    }

    [Fact]
    public void TryCompute_EmptyGitlinkWithStagedCommit_KeepsHeadCommitInDigest()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var originalCommit = fixture.Git("rev-parse", "HEAD").Trim();
        fixture.Git("update-index", "--add", "--cacheinfo", $"160000,{originalCommit},special");
        fixture.Git("commit", "-m", "tracked gitlink");
        var stagedCommit = fixture.Git("rev-parse", "HEAD").Trim();
        fixture.Git("update-index", "--cacheinfo", $"160000,{stagedCommit},special");
        Assert.StartsWith($"160000 commit {originalCommit}", fixture.Git("ls-tree", "HEAD", "--", "special"));
        Assert.StartsWith($"160000 {stagedCommit} ", fixture.Git("ls-files", "--stage", "--", "special"));
        Assert.Empty(Directory.CreateDirectory(Path.Combine(fixture.Repo, "special")).EnumerateFileSystemInfos());

        var head = fixture.Git("rev-parse", "HEAD^{tree}").Trim();
        var expected = fixture.OriginalDigest();
        Assert.Equal("wbc1:git-tree:" + head, expected);
        AssertInProcess(fixture, expected);
    }

    private static void CreateLink(string path, string target)
    {
        try
        {
            File.CreateSymbolicLink(path, target);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or NotSupportedException ||
            error is IOException && (error.HResult & 0xffff) is 1 or 13 or 50 or 95 or 1314)
        {
            Assert.Skip("Symbolic-link creation requires host support and permission: " + error.Message);
        }
        Assert.Equal(target, new FileInfo(path).LinkTarget);
    }

    [Theory]
    [InlineData("same-file-reinclude", "keep.log", "drop.log")]
    [InlineData("deeper-overrides-root", "sub/run.trx", "top.trx")]
    [InlineData("excluded-parent-stays-ignored", "visible", "ignored/keep.txt")]
    [InlineData("info-exclude-negation", "keep.local", "drop.local")]
    public void TryCompute_NegatedIgnoreRule_MatchesFourStepDigestWithoutStatus(
        string shape, string included, string excluded)
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var rootIgnore = Path.Combine(fixture.Repo, ".gitignore");
        switch (shape)
        {
            case "same-file-reinclude":
                File.AppendAllText(rootIgnore, "*.log\n!\n!keep.log\n!drop.log\ndrop.log\n");
                break;
            case "deeper-overrides-root":
                File.AppendAllText(rootIgnore, "*.trx\n");
                var nested = Directory.CreateDirectory(Path.Combine(fixture.Repo, "sub"));
                File.WriteAllText(Path.Combine(nested.FullName, ".gitignore"), "!*.trx\n");
                fixture.Git("add", "sub/.gitignore");
                fixture.Git("commit", "-m", "nested ignore");
                break;
            case "excluded-parent-stays-ignored":
                File.AppendAllText(rootIgnore, "!ignored/keep.txt\n");
                var ignored = Directory.CreateDirectory(Path.Combine(fixture.Repo, "ignored"));
                File.WriteAllText(Path.Combine(ignored.FullName, ".gitignore"), "!keep.txt\n");
                // A tracked file makes the scanner descend even though the directory is excluded.
                fixture.Git("add", "-f", "ignored/.gitignore");
                fixture.Git("commit", "-m", "tracked ignore in excluded directory");
                break;
            case "info-exclude-negation":
                var userGit = Directory.CreateDirectory(Path.Combine(fixture.Root, "git"));
                File.WriteAllText(Path.Combine(userGit.FullName, "ignore"), "keep.local\n");
                var info = Directory.CreateDirectory(Path.Combine(fixture.Repo, ".git", "info"));
                File.WriteAllText(Path.Combine(info.FullName, "exclude"), "*.local\n!keep.local\n");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, null);
        }

        File.WriteAllText(Path.Combine(fixture.Repo, included), "included\n");
        File.WriteAllText(Path.Combine(fixture.Repo, excluded), "excluded\n");
        Assert.Equal(excluded, fixture.Git("check-ignore", excluded).Trim());
        Assert.Equal(included, fixture.Git("ls-files", "--others", "--exclude-standard").Trim());
        AssertInProcess(fixture, fixture.OriginalDigest());
    }

    [Theory]
    [InlineData("[ab].tmp", "a.tmp", "c.tmp", false)]
    [InlineData("[a-c]x.tmp", "bx.tmp", "dx.tmp", false)]
    [InlineData("[0-9].tmp", "5.tmp", "a.tmp", false)]
    [InlineData("[a-a].tmp", "a.tmp", "b.tmp", false)]
    [InlineData("[a-cx-z].tmp", "y.tmp", "d.tmp", false)]
    [InlineData("[!a]*.log", "drop.log", "allow.log", false)]
    [InlineData("[^0-9]*.dat", "drop.dat", "2keep.dat", false)]
    [InlineData("[]a-c]z.tmp", "]z.tmp", "dz.tmp", false)]
    [InlineData(@"[a\]]z.tmp", "]z.tmp", "dz.tmp", false)]
    [InlineData("[-a]h.tmp", "-h.tmp", "bh.tmp", false)]
    [InlineData("[a-]h.tmp", "-h.tmp", "bh.tmp", false)]
    [InlineData(@"\#hash.tmp", "#hash.tmp", "hash.tmp", false)]
    [InlineData(@"\!bang.tmp", "!bang.tmp", "bang.tmp", false)]
    [InlineData(@"a\ b.tmp", "a b.tmp", "ab.tmp", false)]
    [InlineData(@"\[x\].tmp", "[x].tmp", "x.tmp", false)]
    [InlineData("[b].tmp\nspace\\   ", "b.tmp", "space", false)]
    [InlineData("[!x]*.trx", "sub/run.trx", "run.trx", false)]
    [InlineData("[a-c].tmp", "B.TMP", "D.TMP", true)]
    [InlineData("[A-C].tmp", "b.tmp", "d.tmp", true)]
    [InlineData("[A-C].tmp", "B.tmp", "a.tmp", false)]
    public void TryCompute_IgnoreClassOrEscape_MatchesGitWithoutWarmLaunches(
        string line, string excluded, string included, bool ignoreCase)
    {
        using var fixture = new WorktreeTreeDigestFixture();
        fixture.Git("config", "core.ignorecase", ignoreCase ? "true" : "false");
        var directory = Path.GetDirectoryName(excluded);
        if (string.IsNullOrEmpty(directory))
        {
            File.AppendAllText(Path.Combine(fixture.Repo, ".gitignore"), line + "\n");
        }
        else
        {
            var nested = Directory.CreateDirectory(Path.Combine(fixture.Repo, directory));
            File.WriteAllText(Path.Combine(nested.FullName, ".gitignore"), line + "\n");
            fixture.Git("add", "--", directory);
            fixture.Git("commit", "-m", "nested ignore class");
        }

        File.WriteAllText(Path.Combine(fixture.Repo, excluded), "excluded\n");
        File.WriteAllText(Path.Combine(fixture.Repo, included), "included\n");
        Assert.Equal(excluded, fixture.Git("check-ignore", "--", excluded).Trim());
        Assert.Equal(included, fixture.Git("ls-files", "--others", "--exclude-standard").Trim());
        var expected = fixture.OriginalDigest();
        _ = fixture.Compute(); // Warm the HEAD listing before measuring launches.
        var before = WorktreeChangeSetScanner.ThreadFallbackCount;

        Assert.Equal(expected, fixture.Compute());
        Assert.Empty(fixture.Launches);
        Assert.Equal(before, WorktreeChangeSetScanner.ThreadFallbackCount);
        Assert.Null(WorktreeChangeSetScanner.LastDeclineReason);
    }

    [Fact]
    public void TryCompute_WarmIgnoreClass_LaunchesLessGitThanForcedDecline()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        File.WriteAllText(Path.Combine(fixture.Repo, "cache-identity"), Guid.NewGuid().ToString("N") + "\n");
        fixture.Git("add", "-A");
        fixture.Git("commit", "-m", "unique tree");
        File.AppendAllText(Path.Combine(fixture.Repo, ".gitignore"), "[ab].tmp\n");
        File.WriteAllText(Path.Combine(fixture.Repo, "a.tmp"), "excluded\n");
        File.WriteAllText(Path.Combine(fixture.Repo, "visible"), "included\n");
        Assert.Equal("a.tmp", fixture.Git("check-ignore", "a.tmp").Trim());
        Assert.Equal("visible", fixture.Git("ls-files", "--others", "--exclude-standard").Trim());
        var expected = fixture.OriginalDigest();
        _ = fixture.Compute(); // Both measurements use the same warm HEAD tree.
        var before = WorktreeChangeSetScanner.ThreadFallbackCount;

        Assert.Equal(expected, fixture.Compute());
        var supportedLaunches = fixture.Launches.Count;
        Assert.Empty(fixture.Launches);
        Assert.Equal(before, WorktreeChangeSetScanner.ThreadFallbackCount);

        var info = Directory.CreateDirectory(Path.Combine(fixture.Repo, ".git", "info"));
        File.AppendAllText(Path.Combine(info.FullName, "exclude"), "[[:alpha:]]never.tmp\n");
        Assert.Equal(expected, fixture.OriginalDigest());
        Assert.Equal(expected, fixture.Compute());
        Assert.True(supportedLaunches < fixture.Launches.Count);
        Assert.Single(fixture.Launches, launch => launch.Arguments[0] == "status");
        Assert.Equal(before + 1, WorktreeChangeSetScanner.ThreadFallbackCount);
        Assert.Contains("named character class", WorktreeChangeSetScanner.LastDeclineReason);
    }

    [Fact]
    public void TryCompute_RepositoryRootIgnoreNegations_MatchesFourStepDigest()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        // Keep the root .gitignore groups in their original order.
        File.WriteAllText(Path.Combine(fixture.Repo, ".gitignore"), """
            *.trx
            !scripts/fixtures/test-cost-ranking/**/*.trx
            !scripts/fixtures/test-cost-ranking/*.trx
            !scripts/fixtures/test-cost-ranking-invalid/*.trx

            .env
            .env.*
            !.env.example
            """ + "\n");
        fixture.Git("commit", "-am", "repository root ignore rules");
        File.WriteAllText(Path.Combine(fixture.Repo, "tracked.txt"), "tracked edit\n");
        File.WriteAllText(Path.Combine(fixture.Repo, ".env.example"), "included\n");
        Assert.Equal("tracked.txt", fixture.Git("diff", "--name-only").Trim());
        Assert.Equal(".env.example", fixture.Git("ls-files", "--others", "--exclude-standard").Trim());
        AssertInProcess(fixture, fixture.OriginalDigest());
    }

    [Fact]
    public void TryCompute_UserIgnore_UsesTheGitXdgLocationAndDoesNotIgnoreTrackedEdits()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var userGit = Directory.CreateDirectory(Path.Combine(fixture.Root, "git"));
        File.WriteAllText(Path.Combine(userGit.FullName, "ignore"), "*.txt\n");
        File.WriteAllText(Path.Combine(fixture.Repo, "ignore-me.txt"), "untracked and excluded\n");
        File.WriteAllText(Path.Combine(fixture.Repo, "tracked.txt"), "tracked and included\n");
        Assert.Equal("ignore-me.txt", fixture.Git("check-ignore", "ignore-me.txt").Trim());
        Assert.Contains("tracked.txt", fixture.Git("diff", "--name-only"));
        AssertInProcess(fixture, fixture.OriginalDigest());
    }

    [Fact]
    public void TryCompute_SameSizeEditWithRacyIndexTimestamp_HashesTheTrackedFile()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var tracked = Path.Combine(fixture.Repo, "tracked.txt");
        var index = Path.Combine(fixture.Repo, ".git", "index");
        var original = fixture.OriginalDigest();
        var originalTime = File.GetLastWriteTimeUtc(tracked);
        var originalLength = new FileInfo(tracked).Length;
        File.WriteAllText(tracked, "two\none\n");
        File.SetLastWriteTimeUtc(tracked, originalTime);
        File.SetLastWriteTimeUtc(index, originalTime);
        Assert.Equal(originalLength, new FileInfo(tracked).Length);
        Assert.Equal(File.GetLastWriteTimeUtc(index), File.GetLastWriteTimeUtc(tracked));
        var expected = fixture.OriginalDigest();
        Assert.NotEqual(original, expected);
        AssertInProcess(fixture, expected);
    }

    private static void AssertInProcess(WorktreeTreeDigestFixture fixture, string expected)
    {
        var before = WorktreeChangeSetScanner.ThreadFallbackCount;
        Assert.Equal(expected, fixture.Compute());
        Assert.Equal(before, WorktreeChangeSetScanner.ThreadFallbackCount);
        Assert.All(fixture.Launches, launch => Assert.Equal("ls-tree", launch.Arguments[0]));
    }
}
