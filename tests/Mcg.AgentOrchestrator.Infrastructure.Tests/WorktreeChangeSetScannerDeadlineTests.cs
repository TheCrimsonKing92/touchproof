using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: fixture repositories and deadline overrides are isolated to each test.
public sealed class WorktreeChangeSetScannerDeadlineTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public void ScanStopsAtInjectedDeadlineWithEntryCount(int entries)
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var clock = new EntryClock(entries);
        var resolveHead = Assert.IsType<Func<string, Func<string, string?>, string?>>(
            WorktreeCleanTreeFastPath.HeadTreeResolver);

        Assert.False(WorktreeChangeSetScanner.TryScan(fixture.Repo, fixture.ReadEnvironment, resolveHead,
            id => WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, id, WorktreeTreeDigest.Run),
            out var changeSet, out var failure, deadline: new(clock, TimeSpan.FromSeconds(60))));

        Assert.Null(changeSet);
        Assert.Equal(new WorktreeScanDeadlineFailure(entries, 60_000), failure);
        Assert.Contains(": scan-deadline", WorktreeChangeSetScanner.LastDeclineReason);
        Assert.Equal(entries + 2, clock.Reads);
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
        using var deadline = WorktreeScanDeadline.UseFactory((_, _) => DeadlineAfter(2));

        var verdict = WorkerBuildReceipt.Evaluate(receipt, fixture.Repo);

        Assert.False(verdict.Matches);
        Assert.Equal("digest-unavailable", verdict.Reason);
        Assert.Equal("step=scan-deadline exit=-1 entries=2 elapsed_ms=60000", verdict.Detail);
    }

    [Fact]
    public void ScanInsideDeadlineReturnsOriginalDigest()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        File.WriteAllText(Path.Combine(fixture.Repo, "tracked.txt"), "changed\n");
        File.WriteAllText(Path.Combine(fixture.Repo, "new.txt"), "added\n");
        var expected = fixture.OriginalDigest();
        var clock = new EntryClock(int.MaxValue);
        using var deadline = WorktreeScanDeadline.UseFactory((_, _) => new(clock, TimeSpan.FromSeconds(60)));

        Assert.Equal(expected, fixture.Compute());
        Assert.True(clock.Reads > 2);
        Assert.DoesNotContain(fixture.Launches, launch => launch.Arguments[0] is "status" or "read-tree" or "add" or "write-tree");
    }

    internal static WorktreeScanDeadline DeadlineAfter(int entries) => new(new EntryClock(entries), TimeSpan.FromSeconds(60));

    private sealed class EntryClock(int entries) : TimeProvider
    {
        internal int Reads { get; private set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() =>
            Reads++ <= entries ? 0 : TimeSpan.FromSeconds(60).Ticks;
    }
}
