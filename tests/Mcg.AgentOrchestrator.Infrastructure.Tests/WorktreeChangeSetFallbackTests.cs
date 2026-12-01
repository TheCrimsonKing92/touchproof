using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: no process-global mutation and each row measures its own thread's counter.
public sealed class WorktreeChangeSetFallbackTests
{
    [Theory]
    [InlineData("negated-pattern", "ignore pattern")]
    [InlineData("character-class", "ignore pattern")]
    [InlineData("worktree-symlink", "symbolic link")]
    [InlineData("gitlink-entry", "nonregular index mode")]
    [InlineData("assume-valid", "assume-valid index entry")]
    [InlineData("skip-worktree", "extended index entry flags")]
    [InlineData("conflict-stage", "nonzero index stage")]
    [InlineData("case-alias", "case alias")]
    public void TryCompute_UnsupportedShape_CountsOneDeclineAndRunsStatus(string shape, string reason)
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var tracked = Path.Combine(fixture.Repo, "tracked.txt");
        var link = Path.Combine(fixture.Repo, "link");
        try
        {
            switch (shape)
            {
                case "negated-pattern":
                    File.AppendAllText(Path.Combine(fixture.Repo, ".gitignore"), "*.log\n!keep.log\n");
                    File.WriteAllText(Path.Combine(fixture.Repo, "keep.log"), "re-included\n");
                    break;
                case "character-class":
                    File.AppendAllText(Path.Combine(fixture.Repo, ".gitignore"), "[ab].tmp\n");
                    File.WriteAllText(Path.Combine(fixture.Repo, "a.tmp"), "excluded\n");
                    Assert.Equal("a.tmp", fixture.Git("check-ignore", "a.tmp").Trim());
                    break;
                case "worktree-symlink": CreateWorktreeLink(fixture, link); break;
                case "gitlink-entry":
                    var commit = fixture.Git("rev-parse", "HEAD").Trim();
                    fixture.Git("update-index", "--add", "--cacheinfo", "160000," + commit + ",special");
                    Assert.StartsWith("160000 ", fixture.Git("ls-files", "--stage", "special"));
                    break;
                case "assume-valid":
                    fixture.Git("update-index", "--assume-unchanged", "tracked.txt");
                    Assert.StartsWith("h ", fixture.Git("ls-files", "-v", "tracked.txt"));
                    break;
                case "skip-worktree":
                    fixture.Git("update-index", "--skip-worktree", "tracked.txt");
                    Assert.StartsWith("S ", fixture.Git("ls-files", "-v", "tracked.txt"));
                    break;
                case "conflict-stage":
                    fixture.Git("checkout", "-b", "other");
                    File.WriteAllText(tracked, "other branch\n");
                    fixture.Git("commit", "-am", "other edit");
                    fixture.Git("checkout", "fixture-main");
                    File.WriteAllText(tracked, "main branch\n");
                    fixture.Git("commit", "-am", "main edit");
                    fixture.GitFails("merge", "other");
                    Assert.StartsWith("u ", fixture.Git("status", "--porcelain=v2", "-z"));
                    break;
                case "case-alias":
                    var oid = fixture.Git("rev-parse", "HEAD:tracked.txt").Trim();
                    fixture.Git("-c", "core.ignorecase=false", "update-index", "--add", "--cacheinfo", "100644," + oid + ",TRACKED.txt");
                    var paths = fixture.Git("ls-files").Split('\n', StringSplitOptions.TrimEntries);
                    Assert.Contains("tracked.txt", paths);
                    Assert.Contains("TRACKED.txt", paths);
                    break;
            }
            // Keep the fallback observably dirty even when index flags hide a tracked edit.
            File.WriteAllText(Path.Combine(fixture.Repo, "visible"), "included\n");
            var expected = fixture.OriginalDigest();
            var before = WorktreeChangeSetScanner.ThreadFallbackCount;
            Assert.Equal(expected, fixture.Compute());
            Assert.Equal(before + 1, WorktreeChangeSetScanner.ThreadFallbackCount);
            var decline = WorktreeChangeSetScanner.LastDeclineReason;
            Assert.NotNull(decline);
            Assert.Matches(@"^WorktreeChangeSetScanner\.cs:[1-9][0-9]*: ", decline);
            Assert.Contains(reason, decline);
            Assert.Single(fixture.Launches, launch => launch.Arguments[0] == "status");
        }
        finally
        {
            if (shape == "worktree-symlink" && OperatingSystem.IsWindows() && Directory.Exists(link))
                Directory.Delete(link);
        }
    }

    [Fact]
    public void TryCompute_OrdinaryIndexNameLength_StaysInProcess()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        Assert.StartsWith("100644 ", fixture.Git("ls-files", "--stage", "tracked.txt"));
        var expected = fixture.OriginalDigest();
        var before = WorktreeChangeSetScanner.ThreadFallbackCount;
        Assert.Equal(expected, fixture.Compute());
        Assert.Equal(before, WorktreeChangeSetScanner.ThreadFallbackCount);
        Assert.Null(WorktreeChangeSetScanner.LastDeclineReason);
        Assert.All(fixture.Launches, launch => Assert.Equal("ls-tree", launch.Arguments[0]));
    }

    private static void CreateWorktreeLink(WorktreeTreeDigestFixture fixture, string link)
    {
        if (OperatingSystem.IsWindows())
        {
            // A junction exercises the same reparse-point rejection without the symlink privilege.
            var target = Directory.CreateDirectory(Path.Combine(fixture.Root, "link-target"));
            var result = TestChildProcessCapture.Run(new ProcessStartInfo
            {
                FileName = "cmd.exe", WorkingDirectory = fixture.Repo, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "/d", "/c", "mklink", "/J", link, target.FullName },
            });
            Assert.Equal(0, result.ExitCode);
        }
        else File.CreateSymbolicLink(link, Path.Combine(fixture.Repo, "tracked.txt"));
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
    }
}
