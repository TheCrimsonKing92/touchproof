using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class SelectedExecutionBackstopSnapshotPrunerTests
{
    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task ApplyKeepsNewestSnapshotAndEveryRecord()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        await SeedSnapshotsAndRecordsAsync(fixture);
        var snapshots = await fixture.ReadSnapshotsAsync();
        var records = await fixture.ReadRecordsAsync();
        var newest = snapshots[^1];

        var (plan, result) = await new SelectedExecutionBackstopSnapshotPruner(fixture.Events).ApplyAsync();

        Assert.Equal(3, plan.SnapshotRows);
        Assert.Equal(newest.Sequence, plan.RetainedSequence);
        Assert.Equal(2, result.RowsDeleted);
        Assert.Equal(newest, Assert.Single(await fixture.ReadSnapshotsAsync()));
        Assert.Equal(records, await fixture.ReadRecordsAsync());
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task FreshAndCachedProjectionsMatchAfterPruning()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        await SeedSnapshotsAndRecordsAsync(fixture);
        var cached = fixture.CreateCountingStore(_ => { });
        var before = Assert.IsType<SelectedExecutionBackstopState>(await cached.ReadAsync());
        Assert.Equal("main-1", before.RangeStartCommit);
        var unreadable = Assert.Single(before.RangeLandings);
        Assert.Equal("main-2", unreadable.Commit);
        Assert.True(unreadable.RecordUnreadable);

        var (_, result) = await new SelectedExecutionBackstopSnapshotPruner(fixture.Events).ApplyAsync();

        Assert.Equal(2, result.RowsDeleted);
        var expected = JsonSerializer.Serialize(before);
        Assert.Equal(expected, JsonSerializer.Serialize(await cached.ReadAsync()));
        Assert.Equal(expected, JsonSerializer.Serialize(await fixture.CreateCountingStore(_ => { }).ReadAsync()));
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ApplyReportsNothingToPruneWithZeroOrOneSnapshot(int snapshotCount)
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        RunEventRecord? snapshot = null;
        if (snapshotCount == 1)
        {
            await fixture.Store.WriteAsync("range-start", new("main-0"), fixture.Now);
            await fixture.Land();
            snapshot = Assert.Single(await fixture.ReadSnapshotsAsync());
        }
        var before = await fixture.ReadBackstopRowsAsync();

        var (plan, result) = await new SelectedExecutionBackstopSnapshotPruner(fixture.Events).ApplyAsync();

        Assert.Equal(snapshotCount, plan.SnapshotRows);
        Assert.Equal(snapshot?.Sequence, plan.RetainedSequence);
        Assert.Equal(0, plan.PrunableRows);
        Assert.Equal(0, plan.PrunablePayloadBytes);
        Assert.True(plan.NothingToPrune);
        Assert.Equal(default(RunEventTypePruneResult), result);
        Assert.Equal(before, await fixture.ReadBackstopRowsAsync());
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task LandingAfterPruneAddsOneSmallRecordAndFreshReadLoadsOnlyTheRetainedSnapshotAndTail()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        await SeedSnapshotsAndRecordsAsync(fixture);
        var newest = (await fixture.ReadSnapshotsAsync())[^1];
        var existingTail = Assert.Single(await fixture.ReadRecordsAsync(newest.Sequence));
        var (_, result) = await new SelectedExecutionBackstopSnapshotPruner(fixture.Events).ApplyAsync();
        Assert.Equal(2, result.RowsDeleted);

        await fixture.Coordinator.NoteLandingAsync("goal-3", "main-3", AcceptanceSelectedExecutionRecord.Disabled, "main-2");

        var landing = Assert.Single(await fixture.ReadBackstopRowsAsync(existingTail.Sequence));
        Assert.Equal(SelectedExecutionBackstopStore.RecordEventType, landing.EventType);
        Assert.Equal(SelectedExecutionBackstopStore.LandingId("goal-3", "main-3"), landing.EventId);
        Assert.InRange(Encoding.UTF8.GetByteCount(Assert.IsType<string>(landing.PayloadJson)), 1, 99_999);
        var materialized = new List<RunEventRecord>();
        var state = Assert.IsType<SelectedExecutionBackstopState>(
            await fixture.CreateCountingStore(materialized.Add).ReadAsync());
        Assert.Equal(3, state.LastLandingOrdinal);
        Assert.Equal(new[] { "main-2", "main-3" }, state.RangeLandings.Select(row => row.Commit));
        Assert.Equal(new[] { newest, existingTail, landing }, materialized);
    }

    private static async Task SeedSnapshotsAndRecordsAsync(SelectedExecutionBackstopFixture fixture)
    {
        await fixture.Store.WriteAsync("range-start", new("main-0"), fixture.Now);
        await fixture.Land();
        await fixture.Store.WriteAsync("compacted", (await fixture.Store.ReadAsync())!, fixture.Now);
        await fixture.Store.WriteAsync("range-reset", new("main-1", CoveredCommit: "main-1", LastLandingOrdinal: 1), fixture.Now);
        await fixture.Coordinator.NoteLandingAsync("goal-2", "main-2", null, "main-1");
    }
}
