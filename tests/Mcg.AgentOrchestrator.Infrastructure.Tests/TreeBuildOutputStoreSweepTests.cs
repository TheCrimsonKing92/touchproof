using System.Globalization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: storage, the database and link targets are instance-owned.
public sealed class TreeBuildOutputStoreSweepTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("tree-sweep-").FullName;
    private static readonly DateTime Oldest = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private DotnetBuildStorageRoot Storage => new(Path.Combine(_temp, "isolated"));
    private string StoreRoot => TreeBuildOutputStore.StoreDirectory(Storage.RootPath);

    [Fact]
    public void AggregateBudget_EvictsOldestAcrossStoresAndStopsWithinBudget()
    {
        var first = SeedEntry(Repository("a"), 0, 12);
        var second = SeedEntry(Repository("b"), 1, 12);
        var third = SeedEntry(Repository("a"), 2, 12);
        var newest = SeedEntry(Repository("b"), 3, 12);
        var sweep = new TreeBuildOutputStoreSweep(Storage, TimeProvider.System);

        var result = sweep.Run(24);

        Assert.Equal((24L, 2, 24L, 0), (result.StoredBytes, result.Reclaimed, result.Bytes, result.Skipped));
        Assert.False(Directory.Exists(first));
        Assert.False(Directory.Exists(second));
        Assert.True(Directory.Exists(third));
        Assert.True(Directory.Exists(newest));

        var withinBudget = sweep.Run(24);

        Assert.Equal((24L, 0, 0L, 0), (withinBudget.StoredBytes, withinBudget.Reclaimed, withinBudget.Bytes, withinBudget.Skipped));
        Assert.EndsWith("reclaimed-bytes-by-reason=none", withinBudget.SummaryLine);
        Assert.True(Directory.Exists(third));
        Assert.True(Directory.Exists(newest));
    }

    [Fact]
    public void LinkedAndHeldStores_AreSkippedWithoutChangingOutsideFiles()
    {
        var target = Path.Combine(_temp, "outside");
        var outsideEntry = SeedEntry(target, 0, 80);
        var heldRepository = Repository("held");
        var heldEntry = SeedEntry(heldRepository, 1, 70);
        var eligibleEntry = SeedEntry(Repository("eligible"), 2, 20);
        var sibling = Path.Combine(Storage.RootPath, "unrelated.bin");
        File.WriteAllText(sibling, "keep");
        var linked = Repository("linked");
        CreateDirectoryLink(linked, target);
        try
        {
            using var held = File.Open(Path.Combine(heldRepository, ".lock"), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None);

            var result = new TreeBuildOutputStoreSweep(Storage, TimeProvider.System).Run(0);

            Assert.Equal((0L, 1, 20L, 2), (result.StoredBytes, result.Reclaimed, result.Bytes, result.Skipped));
            Assert.False(Directory.Exists(eligibleEntry));
            Assert.Equal(Payload(80), File.ReadAllBytes(PayloadPath(outsideEntry)));
            Assert.Equal(Payload(70), File.ReadAllBytes(PayloadPath(heldEntry)));
            Assert.False(File.Exists(Path.Combine(target, ".lock")));
            Assert.Equal("keep", File.ReadAllText(sibling));
        }
        finally
        {
            if (Directory.Exists(linked)) Directory.Delete(linked);
        }
    }

    [Fact]
    public void NestedLinks_KeepTheirEntryAndCountTheStoreOnce()
    {
        var repository = Repository("partial");
        var outside = SeedEntry(Path.Combine(_temp, "outside"), 0, 80);
        var protectedEntry = SeedEntry(repository, 1, 30);
        var eligible = SeedEntry(repository, 2, 20);
        var firstLink = Path.Combine(protectedEntry, "outside");
        var secondLink = Path.Combine(Path.GetDirectoryName(protectedEntry)!, "linked-entry");
        CreateDirectoryLink(firstLink, outside);
        try
        {
            CreateDirectoryLink(secondLink, outside);
            try
            {
                var result = new TreeBuildOutputStoreSweep(Storage, TimeProvider.System).Run(0);

                Assert.Equal((30L, 1, 20L, 1), (result.StoredBytes, result.Reclaimed, result.Bytes, result.Skipped));
                Assert.False(Directory.Exists(eligible));
                Assert.Equal(Payload(30), File.ReadAllBytes(PayloadPath(protectedEntry)));
                Assert.Equal(Payload(80), File.ReadAllBytes(PayloadPath(outside)));
            }
            finally
            {
                if (Directory.Exists(secondLink)) Directory.Delete(secondLink);
            }
        }
        finally
        {
            if (Directory.Exists(firstLink)) Directory.Delete(firstLink);
        }
    }

    [Fact]
    public void OverBudget_StopsAtTheSweepWideEntryLimit()
    {
        var repositories = new[] { Repository("a"), Repository("b"), Repository("c") };
        var entries = Enumerable.Range(0, TreeBuildOutputStoreSweep.MaxEntriesPerSweep + 1)
            .Select(index => SeedEntry(repositories[index % repositories.Length], index, 1)).ToArray();

        var result = new TreeBuildOutputStoreSweep(Storage, TimeProvider.System).Run(0);

        Assert.Equal((1L, 100, 100L, 0), (result.StoredBytes, result.Reclaimed, result.Bytes, result.Skipped));
        Assert.Equal(entries[^1], Assert.Single(entries.Where(Directory.Exists)));
    }

    [Fact]
    public void EntryRefreshedAfterListing_IsNotRemoved()
    {
        var repository = Repository("refreshed");
        var entry = SeedEntry(repository, 0, 12);
        var store = new TreeBuildOutputStore(repository);
        var sizes = store.TryListEntrySizes(out var skipped);
        Assert.False(skipped);
        var candidate = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<TreeBuildOutputStore.EntrySize>>(sizes));
        Directory.SetLastWriteTimeUtc(entry, Oldest.AddHours(1));

        Assert.False(store.TryRemoveEntry(candidate));
        Assert.Equal(Payload(12), File.ReadAllBytes(PayloadPath(entry)));
    }

    [Fact]
    public void OwnedRootSweep_EmitsAndClassifiesAggregateBudgetSummary()
    {
        var repo = Path.Combine(_temp, "repo");
        var db = Path.Combine(repo, ".orchestrator", "state.db");
        StateDbMigrations.EnsureUpToDate(db);
        var oldest = SeedEntry(Repository("a"), 0, 12);
        var newest = SeedEntry(Repository("b"), 1, 12);

        var result = TerminalGoalSweep.ReapOwnedBuildRootsCore(db, Storage, new TerminalGoalSweep.OwnedRootSweepState(),
            canonicalRepoRoot: repo, reclaimGoalRoots: false,
            policy: ConductorAutonomyPolicy.Conservative with { BuildRootRetentionDays = 0, TreeOutputStoreMaxBytes = 12 });

        var line = Assert.Single(result.OperatorEvents,
            line => line.StartsWith("SWEEP_TREE_OUTPUT_STORE_RETENTION ", StringComparison.Ordinal));
        var fields = line.Split(' ').Skip(1).Select(token => token.Split('=', 2))
            .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
        Assert.Equal(6, fields.Count);
        Assert.Equal("12", fields["size-budget-bytes"]);
        Assert.Equal("12", fields["stored-bytes"]);
        Assert.Equal("1", fields["reclaimed"]);
        Assert.Equal("0", fields["skipped"]);
        Assert.Equal("tree-output-store:12", fields["reclaimed-bytes-by-reason"]);
        var reasonBytes = fields["reclaimed-bytes-by-reason"].Split(',')
            .Sum(reason => long.Parse(reason.Split(':', 2)[1], CultureInfo.InvariantCulture));
        Assert.Equal(reasonBytes, long.Parse(fields["bytes"], CultureInfo.InvariantCulture));
        Assert.False(Directory.Exists(oldest));
        Assert.True(Directory.Exists(newest));
        Assert.True(ConductProgressEventClassifier.TryClassify(line, out var kind, out var goalId));
        Assert.Equal("sweep-tree-output-store-retention", kind);
        Assert.Null(goalId);
    }

    private string Repository(string name) => Path.Combine(StoreRoot, TreeBuildOutputStore.HashKey(name));

    private static string SeedEntry(string repository, int order, int bytes)
    {
        var entry = Path.Combine(repository, TreeBuildOutputStore.HashKey("tree"), $"entry-{order}");
        Directory.CreateDirectory(entry);
        File.WriteAllBytes(PayloadPath(entry), Payload(bytes));
        Directory.SetLastWriteTimeUtc(entry, Oldest.AddMinutes(order));
        return entry;
    }

    private static string PayloadPath(string entry) => Path.Combine(entry, "payload.bin");
    private static byte[] Payload(int bytes) => Enumerable.Range(0, bytes).Select(index => (byte)index).ToArray();

    private void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            WorkingDirectory = _temp,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "/d", "/c", "mklink", "/J", ExtendedLengthPath.Convert(link), ExtendedLengthPath.Convert(target) }
        };
        startInfo.Environment.Clear();
        startInfo.Environment["SystemRoot"] = Path.GetDirectoryName(Environment.SystemDirectory)!;
        var created = TestChildProcessCapture.Run(startInfo);
        Assert.True(created.ExitCode == 0, created.Stdout + created.Stderr);
    }

    public void Dispose() => Directory.Delete(_temp, recursive: true);
}
