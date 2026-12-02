using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its stores and database paths.
public sealed class SelectedExecutionBackstopRecordWriteTests
{
    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task OneMoreLandingWritesOneSmallRowWithoutRetainedCommits()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var skipped = Enumerable.Range(1, 200)
            .Select(index => $"Candidate.Deep.Project.Namespace.Component{index:D4}RegressionTests").ToArray();
        var retained = Enumerable.Range(1, 200)
            .Select(index => new SelectedExecutionBackstopLanding(index, $"seed-goal-{index:D4}", $"[seed-commit-{index:D4}]",
                Applied: true) { SkippedClasses = skipped }).ToArray();
        var baseline = new SelectedExecutionBackstopState("range-start", LastLandingOrdinal: 200, Landings: retained);
        await fixture.Store.WriteAsync("landing", baseline, fixture.Now);
        var seed = Assert.Single(await fixture.ReadSnapshotsAsync());
        Assert.True(Encoding.UTF8.GetByteCount(Assert.IsType<string>(seed.PayloadJson)) > 100_000);

        await fixture.Land("fresh-goal", "fresh-commit");

        var row = Assert.Single(await fixture.ReadBackstopRowsAsync(seed.Sequence));
        Assert.Equal(SelectedExecutionBackstopStore.RecordEventType, row.EventType);
        Assert.Equal(SelectedExecutionBackstopStore.LandingId("fresh-goal", "fresh-commit"), row.EventId);
        var payload = Assert.IsType<string>(row.PayloadJson);
        Assert.InRange(Encoding.UTF8.GetByteCount(payload), 1, 99_999);
        Assert.Contains("fresh-commit", payload, StringComparison.Ordinal);
        Assert.All(retained, landing => Assert.DoesNotContain(landing.Commit, payload, StringComparison.Ordinal));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task CompactionBoundsTheTailAndPreservesEveryLandingIdAcrossRestart()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        for (var index = 1; index <= 199; index++)
            await fixture.Land($"goal-{index}", $"commit-{index}", AcceptanceSelectedExecutionRecord.Disabled);

        var rangeStart = Assert.Single(await fixture.ReadSnapshotsAsync());
        Assert.Equal("range-start", rangeStart.Operation);
        var restarted = fixture.CreateCoordinator(store: fixture.CreateCountingStore(_ => { }));
        for (var index = 200; index <= 205; index++)
            await restarted.NoteLandingAsync($"goal-{index}", $"commit-{index}", AcceptanceSelectedExecutionRecord.Disabled, "main-0");

        // The oldest landing has fallen out of the retained state and the 200th is in the compacted prefix.
        await restarted.NoteLandingAsync("goal-1", "commit-1", AcceptanceSelectedExecutionRecord.Disabled, "main-0");
        await restarted.NoteLandingAsync("goal-200", "commit-200", AcceptanceSelectedExecutionRecord.Disabled, "main-0");

        var snapshots = await fixture.ReadSnapshotsAsync();
        Assert.Equal(2, snapshots.Count);
        Assert.Equal(rangeStart, snapshots[0]);
        var compacted = snapshots[^1];
        Assert.Equal("compacted", compacted.Operation);
        var landingRows = await fixture.ReadRecordsAsync();
        Assert.Equal(205, landingRows.Count);
        Assert.Equal(landingRows[199].Sequence + 1, compacted.Sequence);

        var reads = new List<RunEventRecord>();
        var reader = fixture.CreateCountingStore(reads.Add);
        var state = Assert.IsType<SelectedExecutionBackstopState>(await reader.ReadAsync());
        Assert.Equal(205, state.LastLandingOrdinal);
        Assert.Equal(200, state.RangeLandings.Count);
        Assert.Equal(compacted, reads[0]);
        Assert.Equal(landingRows.Skip(200), reads.Skip(1));
        Assert.Equal(6, reads.Count);

        var rowsById = (await fixture.ReadBackstopRowsAsync()).ToLookup(row => row.EventId);
        for (var index = 1; index <= 205; index++)
        {
            var id = SelectedExecutionBackstopStore.LandingId($"goal-{index}", $"commit-{index}");
            Assert.Equal(SelectedExecutionBackstopStore.RecordEventType, Assert.Single(rowsById[id]).EventType);
            Assert.True(await reader.HasLandingAsync($"goal-{index}", $"commit-{index}"));
        }
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task LegacySnapshotsReadUnchangedAndAcceptOneNewLanding()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var original = new SelectedExecutionBackstopState("original-main");
        await fixture.Store.WriteAsync("started", original, fixture.Now);
        var legacyLanding = new SelectedExecutionBackstopLanding(9, "legacy-goal", "legacy-commit", Applied: true)
        {
            SkippedClasses = ["Candidate.LegacyClass"]
        };
        var legacy = original with
        {
            CoveredCommit = "covered-main",
            LastLandingOrdinal = 9,
            Landings = [legacyLanding],
            LandingInstants = [new(9, fixture.Now.AddMinutes(-1))],
            OpenMiss = new("legacy-miss", "original-main", "legacy-commit", ["legacy-goal"], ["Candidate.LegacyClass.Failed"], [], null)
        };
        var legacyId = SelectedExecutionBackstopStore.LandingId(legacyLanding.GoalId, legacyLanding.Commit);
        var baseline = await fixture.Events.AppendAsync(new(SelectedExecutionBackstopStore.EventType,
            null, "landing", "landing", null, JsonSerializer.Serialize(legacy), fixture.Now, legacyId));

        var legacyOnly = fixture.CreateCountingStore(_ => { });
        Assert.Equivalent(legacy, await legacyOnly.ReadAsync(), strict: true);
        Assert.Empty(await fixture.ReadRecordsAsync());

        await fixture.Land("new-goal", "new-commit", AcceptanceSelectedExecutionRecord.Disabled);

        var row = Assert.Single(await fixture.ReadBackstopRowsAsync(baseline.Sequence));
        Assert.Equal(SelectedExecutionBackstopStore.RecordEventType, row.EventType);
        var expected = legacy with
        {
            LastLandingOrdinal = 10,
            Landings = [legacyLanding, new(10, "new-goal", "new-commit", Applied: false)],
            LandingInstants = [legacy.RecordedLandingInstants[0], new(10, fixture.Now)]
        };
        var fresh = fixture.CreateCountingStore(_ => { });
        Assert.Equivalent(expected, await fresh.ReadAsync(), strict: true);
        Assert.True(await fresh.HasLandingAsync(legacyLanding.GoalId, legacyLanding.Commit));
        Assert.True(await fresh.HasLandingAsync("new-goal", "new-commit"));
    }
}
