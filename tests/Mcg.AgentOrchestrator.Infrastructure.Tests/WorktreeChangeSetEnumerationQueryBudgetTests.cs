using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: the fixture and query observer are scoped to this test.
public sealed class WorktreeChangeSetEnumerationQueryBudgetTests
{
    [Fact]
    public void CleanScanUsesTwoListingsPerDirectoryAndAtMostTwentyStateQueries()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires the Windows directory scanner.");
        using var fixture = new WorktreeTreeDigestFixture();
        foreach (var seed in new[] { "tracked.txt", ".gitignore", ".gitattributes" })
            File.Delete(Path.Combine(fixture.Repo, seed));

        var walked = new List<string> { fixture.Repo };
        for (var directoryIndex = 0; directoryIndex < 50; directoryIndex++)
        {
            var directory = Directory.CreateDirectory(Path.Combine(fixture.Repo, $"dir-{directoryIndex:D2}")).FullName;
            walked.Add(directory);
            File.WriteAllText(Path.Combine(directory, ".gitignore"), "/scratch.txt\n");
            File.WriteAllText(Path.Combine(directory, ".gitattributes"), "*.txt text eol=lf\n");
            for (var fileIndex = 0; fileIndex < 38; fileIndex++)
                File.WriteAllText(Path.Combine(directory, $"file-{fileIndex:D2}.txt"), "tracked\n");
        }
        fixture.Git("add", "-A");
        fixture.Git("commit", "-m", "Track 2000 files across 50 directories");

        var rootPrefix = fixture.Repo + Path.DirectorySeparatorChar;
        var queries = new List<string>();
        var enumerations = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var observer = WorktreeChangeSetScanner.ObserveFileSystemQueries(path =>
        {
            if (path.Equals(fixture.Repo, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                queries.Add(path);
        }, directory => enumerations[directory] = enumerations.GetValueOrDefault(directory) + 1);
        var resolveHead = Assert.IsType<Func<string, Func<string, string?>, string?>>(
            WorktreeCleanTreeFastPath.HeadTreeResolver);

        AssertCleanScan();
        Assert.True(queries.Count <= 20,
            $"Observed {queries.Count} state queries under the worktree: {string.Join(", ", queries)}");
        foreach (var directory in walked)
        {
            var count = enumerations.GetValueOrDefault(directory);
            Assert.True(count == 2, $"Enumerated {directory} {count} times.");
        }

        queries.Clear();
        enumerations.Clear();
        using var fallback = WorktreeChangeSetScanner.ForcePerPathState();
        AssertCleanScan();
        Assert.True(queries.Count >= 4_000, $"Forced fallback made {queries.Count} worktree state queries.");

        void AssertCleanScan()
        {
            Assert.True(WorktreeChangeSetScanner.TryScan(fixture.Repo, fixture.ReadEnvironment, resolveHead,
                id => WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, id, WorktreeTreeDigest.Run),
                out var result, out var deadline), WorktreeChangeSetScanner.LastDeclineReason);
            Assert.Null(deadline);
            Assert.NotNull(result);
            Assert.Empty(result.Touched);
            Assert.Equal(2_000, result.HeadEntries.Count);
        }
    }
}
