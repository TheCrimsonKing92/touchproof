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
