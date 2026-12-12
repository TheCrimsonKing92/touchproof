using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each row owns its worktree, observer, and mutation hook.
public sealed class WorktreeChangeSetEnumerationConsistencyTests
{
    public enum Mutation { None, Append, RewriteSameLength, Delete }

    [Theory]
    [InlineData(Mutation.None)]
    [InlineData(Mutation.Append)]
    [InlineData(Mutation.RewriteSameLength)]
    [InlineData(Mutation.Delete)]
    public void ScanReenumeratesTheTrackedFileParentAfterTheMutationHook(Mutation mutation)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires the Windows directory scanner.");
        using var fixture = new WorktreeTreeDigestFixture();
        var directory = Directory.CreateDirectory(Path.Combine(fixture.Repo, "nested")).FullName;
        var tracked = Path.Combine(directory, "target.txt");
        File.WriteAllText(tracked, "before\n");
        fixture.Git("add", "-A");
        fixture.Git("commit", "-m", "Track nested file");

        var hookCalls = 0;
        var firstPassListings = 0;
        var recheckListings = 0;
        using var observer = WorktreeChangeSetScanner.ObserveFileSystemQueries(_ => { }, path =>
        {
            if (!path.Equals(directory, StringComparison.OrdinalIgnoreCase)) return;
            if (hookCalls == 0) firstPassListings++;
            else recheckListings++;
        });
        using var hook = WorktreeChangeSetScanner.BeforeConsistencyRecheck(() =>
        {
            hookCalls++;
            switch (mutation)
            {
                case Mutation.Append:
                    File.AppendAllText(tracked, "extra line\n");
                    break;
                case Mutation.RewriteSameLength:
                    var later = File.GetLastWriteTimeUtc(tracked).AddSeconds(2);
                    File.WriteAllText(tracked, "edited\n");
                    File.SetLastWriteTimeUtc(tracked, later);
                    break;
                case Mutation.Delete:
                    File.Delete(tracked);
                    break;
            }
        });
        var resolveHead = Assert.IsType<Func<string, Func<string, string?>, string?>>(
            WorktreeCleanTreeFastPath.HeadTreeResolver);
        var succeeded = WorktreeChangeSetScanner.TryScan(fixture.Repo, fixture.ReadEnvironment, resolveHead,
            id => WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, id, WorktreeTreeDigest.Run),
            out var result, out var deadline);
        var reason = WorktreeChangeSetScanner.LastDeclineReason;

        Assert.Null(deadline);
        Assert.Equal(1, hookCalls);
        Assert.Equal(1, firstPassListings);
        Assert.Equal(1, recheckListings);
        if (mutation == Mutation.None)
        {
            Assert.True(succeeded, reason);
            Assert.NotNull(result);
            Assert.Empty(result.Touched);
        }
        else
        {
            Assert.False(succeeded);
            Assert.Null(result);
            Assert.EndsWith(": HEAD, index or filesystem changed during scan", reason);
        }
    }
}
