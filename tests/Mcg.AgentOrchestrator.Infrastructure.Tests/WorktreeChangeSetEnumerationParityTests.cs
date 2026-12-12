using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each row owns its worktree and scanner observations.
public sealed class WorktreeChangeSetEnumerationParityTests
{
    public enum ScanMode { ChangeSet, Status, ReportIgnored }

    [Theory]
    [InlineData(ScanMode.ChangeSet, false)]
    [InlineData(ScanMode.Status, false)]
    [InlineData(ScanMode.ReportIgnored, false)]
    [InlineData(ScanMode.ChangeSet, true)]
    [InlineData(ScanMode.Status, true)]
    [InlineData(ScanMode.ReportIgnored, true)]
    public void ScanMatchesPerPathOracle(ScanMode mode, bool replaceTrackedFileWithDirectory)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires the Windows directory scanner.");
        using var fixture = new WorktreeTreeDigestFixture();
        var nested = Directory.CreateDirectory(Path.Combine(fixture.Repo, "nested")).FullName;
        var sameLength = Path.Combine(nested, "same-length.txt");
        var longer = Path.Combine(nested, "longer.txt");
        var deleted = Path.Combine(nested, "deleted.txt");
        File.WriteAllText(sameLength, "before\n");
        File.WriteAllText(longer, "base\n");
        File.WriteAllText(deleted, "delete me\n");
        fixture.Git("add", "-A");
        fixture.Git("commit", "-m", "Add nested files");

        var later = File.GetLastWriteTimeUtc(sameLength).AddSeconds(2);
        File.WriteAllText(sameLength, "edited\n");
        File.SetLastWriteTimeUtc(sameLength, later);
        File.AppendAllText(longer, "extra line\n");
        File.Delete(deleted);
        File.WriteAllText(Path.Combine(nested, "untracked.txt"), "untracked\n");
        var ignored = Directory.CreateDirectory(Path.Combine(fixture.Repo, "ignored")).FullName;
        File.WriteAllText(Path.Combine(ignored, "input.txt"), "ignored\n");
        if (replaceTrackedFileWithDirectory)
        {
            var tracked = Path.Combine(fixture.Repo, "tracked.txt");
            File.Delete(tracked);
            Directory.CreateDirectory(tracked);
        }

        var resolveHead = Assert.IsType<Func<string, Func<string, string?>, string?>>(
            WorktreeCleanTreeFastPath.HeadTreeResolver);
        var actual = Scan();
        using var fallback = WorktreeChangeSetScanner.ForcePerPathState();
        var oracle = Scan();

        Assert.True(actual.Enumerations > 0);
        Assert.True(actual.Queries < oracle.Queries,
            $"Enumeration used {actual.Queries} state queries. The oracle used {oracle.Queries}.");
        Assert.Equal(oracle.Succeeded, actual.Succeeded);
        Assert.Equal(oracle.Reason, actual.Reason);
        if (replaceTrackedFileWithDirectory)
        {
            Assert.False(actual.Succeeded);
            Assert.EndsWith(": worktree entry kind differs from tracked path", actual.Reason);
            Assert.Null(actual.Result);
            Assert.Null(oracle.Result);
            return;
        }

        Assert.True(actual.Succeeded, actual.Reason);
        Assert.Null(actual.Reason);
        Assert.NotNull(actual.Result);
        Assert.NotNull(oracle.Result);
        Assert.Equal(oracle.Result.Head, actual.Result.Head);
        Assert.Equal(oracle.Result.HeadEntries.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
            actual.Result.HeadEntries.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray());
        Assert.Equal(oracle.Result.FileMode, actual.Result.FileMode);
        Assert.Equal(oracle.Result.IgnoredFiles.ToArray(), actual.Result.IgnoredFiles.ToArray());
        Assert.Equal(oracle.Result.PreparedEntries.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
            actual.Result.PreparedEntries.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray());
        Assert.Equal(oracle.Result.Touched.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
            actual.Result.Touched.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray());
        Assert.Equal(mode == ScanMode.ReportIgnored ? new[] { "ignored/input.txt" } : [],
            actual.Result.IgnoredFiles.ToArray());
        if (mode == ScanMode.Status)
        {
            Assert.Empty(actual.Result.Touched);
            Assert.NotNull(actual.Result.Status);
            Assert.NotNull(oracle.Result.Status);
            Assert.Equal(oracle.Result.Status.Tracked.ToArray(), actual.Result.Status.Tracked.ToArray());
            Assert.Equal(oracle.Result.Status.Untracked.ToArray(), actual.Result.Status.Untracked.ToArray());
            Assert.True(actual.Result.Status.IndexDirectories.SetEquals(oracle.Result.Status.IndexDirectories));
            Assert.Equal(new WorktreeChangeSetScanner.StatusEntry[]
            {
                new("nested/deleted.txt", ' ', 'D'),
                new("nested/longer.txt", ' ', 'M'),
                new("nested/same-length.txt", ' ', 'M'),
            }, actual.Result.Status.Tracked.ToArray());
            Assert.Equal(new[] { "nested/untracked.txt" }, actual.Result.Status.Untracked.ToArray());
        }
        else
        {
            Assert.Null(actual.Result.Status);
            Assert.Null(oracle.Result.Status);
            Assert.Equal(new KeyValuePair<string, string?>[]
            {
                new("nested/deleted.txt", "000000"),
                new("nested/longer.txt", "100644"),
                new("nested/same-length.txt", "100644"),
                new("nested/untracked.txt", null),
            }, actual.Result.Touched.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray());
        }

        (bool Succeeded, WorktreeChangeSetScanner.Result? Result, string? Reason, int Queries, int Enumerations) Scan()
        {
            var queries = 0;
            var enumerations = 0;
            using var observer = WorktreeChangeSetScanner.ObserveFileSystemQueries(_ => queries++, _ => enumerations++);
            var succeeded = WorktreeChangeSetScanner.TryScan(fixture.Repo, fixture.ReadEnvironment, resolveHead,
                id => WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, id, WorktreeTreeDigest.Run),
                out var result, out var deadline,
                ignoredFilePredicate: mode == ScanMode.ReportIgnored ? path => path == "ignored/input.txt" : null,
                reportStatus: mode == ScanMode.Status);
            Assert.Null(deadline);
            return (succeeded, result, WorktreeChangeSetScanner.LastDeclineReason, queries, enumerations);
        }
    }

    [Fact]
    public void Scan_OverlongTrackedName_MatchesPerPathDecline()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires the Windows directory scanner.");
        using var fixture = new WorktreeTreeDigestFixture();
        var name = new string('a', 256);
        var fullPath = Path.Combine(fixture.Repo, name);
        var blob = fixture.Git("rev-parse", "HEAD:tracked.txt").Trim();
        fixture.Git("update-index", "--add", "--cacheinfo", $"100644,{blob},{name}");
        fixture.Git("commit", "-m", "Track an overlong Windows path");
        Assert.Equal(blob, fixture.Git("rev-parse", $"HEAD:{name}").Trim());

        var resolveHead = Assert.IsType<Func<string, Func<string, string?>, string?>>(
            WorktreeCleanTreeFastPath.HeadTreeResolver);
        var actual = Scan(forcePerPath: false);
        var oracle = Scan(forcePerPath: true);

        Assert.Contains(fixture.Repo, actual.Enumerations);
        // The per-path scanner still enumerates the root to discover worktree paths.
        Assert.Equal(fixture.Repo, Assert.Single(oracle.Enumerations));
        Assert.Equal(oracle.Reason, actual.Reason);

        (string? Reason, List<string> Enumerations) Scan(bool forcePerPath)
        {
            var queries = new List<string>();
            var enumerations = new List<string>();
            using var fallback = forcePerPath ? WorktreeChangeSetScanner.ForcePerPathState() : null;
            using var observer = WorktreeChangeSetScanner.ObserveFileSystemQueries(queries.Add, enumerations.Add);
            var succeeded = WorktreeChangeSetScanner.TryScan(fixture.Repo, fixture.ReadEnvironment, resolveHead,
                id => WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, id, WorktreeTreeDigest.Run),
                out var result, out var deadline);

            Assert.Contains(fullPath, queries);
            Assert.False(succeeded);
            Assert.Null(result);
            Assert.Null(deadline);
            Assert.NotNull(WorktreeChangeSetScanner.LastDeclineReason);
            return (WorktreeChangeSetScanner.LastDeclineReason, enumerations);
        }
    }
}
