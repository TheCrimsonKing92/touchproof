using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: fixture repositories and deadline overrides are isolated to each test.
public sealed class WorktreeChangeSetScannerDeadlineTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    public void ScanStopsAtInjectedDeadlineWithEntryCount(int successfulChecks, int entries)
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var clock = new ScanClock(successfulChecks);
        var resolveHead = Assert.IsType<Func<string, Func<string, string?>, string?>>(
            WorktreeCleanTreeFastPath.HeadTreeResolver);

        Assert.False(WorktreeChangeSetScanner.TryScan(fixture.Repo, fixture.ReadEnvironment, resolveHead,
            id => WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, id, WorktreeTreeDigest.Run),
            out var changeSet, out var failure, deadline: new(clock, TimeSpan.FromSeconds(60))));

        Assert.Null(changeSet);
        Assert.Equal(new WorktreeScanDeadlineFailure(entries, 60_000), failure);
        Assert.Contains(": scan-deadline", WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Equal(successfulChecks + 2, clock.Reads);
    }

    [Fact]
    public void EntryDeadlineSamplesOncePerBatchOfEntries()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        AddRootEntries(fixture.Repo);
        var clock = new ScanClock(successfulChecks: 2);
        var resolveHead = Assert.IsType<Func<string, Func<string, string?>, string?>>(
            WorktreeCleanTreeFastPath.HeadTreeResolver);

        Assert.False(WorktreeChangeSetScanner.TryScan(fixture.Repo, fixture.ReadEnvironment, resolveHead,
            id => WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, id, WorktreeTreeDigest.Run),
            out var changeSet, out var failure, deadline: new(clock, TimeSpan.FromSeconds(60))));

        Assert.Null(changeSet);
        Assert.Equal(new WorktreeScanDeadlineFailure(256, 60_000), failure);
        Assert.Contains(": scan-deadline", WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Equal(4, clock.Reads);
        Assert.True(clock.Reads < failure!.EntriesObserved);
    }

    [Fact]
    public void DeadlinePassedMidBatchDeclinesAtNextRequiredCheck()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        AddRootEntries(fixture.Repo);
        File.AppendAllText(Path.Combine(fixture.Repo, ".gitignore"), "entry-*.txt\n");
        Directory.CreateDirectory(Path.Combine(fixture.Repo, "queued"));
        var rootEntries = Directory.GetFileSystemEntries(fixture.Repo).Length;
        var clock = new DiscoveryClock();
        var ignoredEntries = 0;
        var resolveHead = Assert.IsType<Func<string, Func<string, string?>, string?>>(
            WorktreeCleanTreeFastPath.HeadTreeResolver);

        Assert.False(WorktreeChangeSetScanner.TryScan(fixture.Repo, fixture.ReadEnvironment, resolveHead,
            id => WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, id, WorktreeTreeDigest.Run),
            out var changeSet, out var failure, ignoredFilePredicate: _ =>
            {
                // Expire after the second entry sample and before dequeuing the next directory.
                if (++ignoredEntries == 270) clock.Timestamp = TimeSpan.FromSeconds(60).Ticks;
                return false;
            }, deadline: new(clock, TimeSpan.FromSeconds(60))));

        Assert.Null(changeSet);
        Assert.Equal(300, ignoredEntries);
        Assert.Equal(new WorktreeScanDeadlineFailure(rootEntries, 60_000), failure);
        Assert.Contains(": scan-deadline", WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Equal(5, clock.Reads);
    }

    [Fact]
    public void ScanChecksDeadlineBetweenQueuedEmptyDirectories()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        Directory.CreateDirectory(Path.Combine(fixture.Repo, "empty-one"));
        Directory.CreateDirectory(Path.Combine(fixture.Repo, "empty-two"));
        var rootEntries = Directory.GetFileSystemEntries(fixture.Repo).Length;
        var resolveHead = Assert.IsType<Func<string, Func<string, string?>, string?>>(
            WorktreeCleanTreeFastPath.HeadTreeResolver);

        // Allow the root dequeue, the first entry sample, and one empty directory dequeue.
        Assert.False(WorktreeChangeSetScanner.TryScan(fixture.Repo, fixture.ReadEnvironment, resolveHead,
            id => WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, id, WorktreeTreeDigest.Run),
            out var changeSet, out var failure, deadline: DeadlineAfter(3)));

        Assert.Null(changeSet);
        Assert.Equal(new WorktreeScanDeadlineFailure(rootEntries, 60_000), failure);
    }

    [Fact]
    public void ScanStopsDuringAttributeTraversalBeforeRecheckingHead()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        File.WriteAllText(Path.Combine(fixture.Repo, "tracked.txt"), "changed\n");
        var expectedEntries = Directory.GetFileSystemEntries(fixture.Repo).Length + 3;
        var clock = new DiscoveryClock();
        var headReads = 0;
        var resolveHead = Assert.IsType<Func<string, Func<string, string?>, string?>>(
            WorktreeCleanTreeFastPath.HeadTreeResolver);

        Assert.False(WorktreeChangeSetScanner.TryScan(fixture.Repo, name =>
        {
            if (name == "GIT_ATTR_NOSYSTEM")
                clock.Timestamp = TimeSpan.FromSeconds(60).Ticks;
            return fixture.ReadEnvironment(name);
        }, (root, environment) =>
        {
            headReads++;
            return resolveHead(root, environment);
        }, id => WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, id, WorktreeTreeDigest.Run),
            out var changeSet, out var failure, deadline: new(clock, TimeSpan.FromSeconds(60))));

        Assert.Null(changeSet);
        Assert.Equal(new WorktreeScanDeadlineFailure(expectedEntries, 60_000), failure);
        Assert.Equal(1, headReads);
    }

    [Fact]
    public void AttributeValidationStopsAfterAnAttributeReadUsesTheRemainingBudget()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var sourcesRead = 0;

        Assert.False(WorktreeDirtyTreeHasher.AttributeSourcesAreSafe(
            fixture.Repo, Path.Combine(fixture.Repo, ".git"), fixture.ReadEnvironment,
            new Dictionary<string, WorktreeDirtyTreeHasher.Entry>(), [],
            (string _, out string contents) =>
            {
                sourcesRead++;
                contents = "# supported attributes\n";
                return true;
            }, () => sourcesRead == 0));

        Assert.Equal(1, sourcesRead);
    }

    [Theory]
    [InlineData(59)]
    [InlineData(61)]
    public void DecliningRepositoryDiscovery_UsesFallbackOnlyWithinDeadline(int elapsedSeconds)
    {
        var root = Path.GetFullPath(Path.GetTempPath());
        var head = new string('a', 40);
        var clock = new DiscoveryClock();
        var fallbackCalls = 0;
        using var deadline = WorktreeScanDeadline.UseFactory((_, _) => new(clock, TimeSpan.FromSeconds(60)));

        var matched = WorktreeCleanTreeFastPath.TryMatchClean(root, name =>
        {
            Assert.Equal("GIT_CONFIG", name);
            clock.Timestamp = TimeSpan.FromSeconds(elapsedSeconds).Ticks;
            return "unsupported-config-override";
        }, (_, _, args) =>
        {
            Assert.Equal("status", args[0]);
            fallbackCalls++;
            return new(0, "", null, false);
        }, (_, _) => head, out var treeId, out _, out _, out var failure);

        if (elapsedSeconds < 60)
        {
            Assert.True(matched);
            Assert.Equal(head, treeId);
            Assert.Equal(1, fallbackCalls);
            Assert.Null(failure);
            Assert.Contains(": repository discovery", WorktreeChangeSetScanner.LastDeclineReason);
        }
        else
        {
            Assert.False(matched);
            Assert.Equal(0, fallbackCalls);
            Assert.Equal(new WorktreeScanDeadlineFailure(0, 61_000), failure);
            Assert.Contains(": scan-deadline", WorktreeChangeSetScanner.LastDeclineReason);
        }
    }

    [Fact]
    public void ReceiptEvaluateMapsScanDeadlineToDigestUnavailable()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var receipt = Path.Combine(fixture.Root, "receipt.json");
        File.WriteAllText(receipt, JsonSerializer.Serialize(new
        {
            schemaVersion = 1, treeDigest = fixture.OriginalDigest(), digestAlgorithm = WorktreeTreeDigest.Algorithm,
            buildOutcome = "success", generatedAtUtc = "2026-01-01T00:00:00Z",
            worktreeRoot = fixture.Repo, configuration = "Debug", projects = Array.Empty<string>()
        }));
        using var deadline = WorktreeScanDeadline.UseFactory((_, _) => DeadlineAfter(1));

        var verdict = WorkerBuildReceipt.Evaluate(receipt, fixture.Repo);

        Assert.False(verdict.Matches);
        Assert.Equal("digest-unavailable", verdict.Reason);
        Assert.Equal("step=scan-deadline exit=-1 entries=0 elapsed_ms=60000", verdict.Detail);
    }

    [Fact]
    public void ScanInsideDeadlineReturnsOriginalDigest()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        File.WriteAllText(Path.Combine(fixture.Repo, "tracked.txt"), "changed\n");
        File.WriteAllText(Path.Combine(fixture.Repo, "new.txt"), "added\n");
        var expected = fixture.OriginalDigest();
        var clock = new ScanClock(int.MaxValue);
        using var deadline = WorktreeScanDeadline.UseFactory((_, _) => new(clock, TimeSpan.FromSeconds(60)));

        Assert.Equal(expected, fixture.Compute());
        Assert.True(clock.Reads > 2);
        Assert.DoesNotContain(fixture.Launches, launch => launch.Arguments[0] is "status" or "read-tree" or "add" or "write-tree");
    }

    internal static WorktreeScanDeadline DeadlineAfter(int successfulChecks) =>
        new(new ScanClock(successfulChecks), TimeSpan.FromSeconds(60));

    private static void AddRootEntries(string root)
    {
        for (var i = 0; i < 300; i++)
            File.WriteAllText(Path.Combine(root, $"entry-{i}.txt"), "untracked\n");
    }

    private sealed class DiscoveryClock : TimeProvider
    {
        internal int Reads { get; private set; }
        internal long Timestamp { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp()
        {
            Reads++;
            return Timestamp;
        }
    }

    internal sealed class ScanClock(int successfulChecks) : TimeProvider
    {
        internal int Reads { get; private set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() =>
            Reads++ <= successfulChecks ? 0 : TimeSpan.FromSeconds(60).Ticks;
    }
}
