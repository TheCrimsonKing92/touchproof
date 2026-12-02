using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its stores and database paths.
public sealed class SelectedExecutionBackstopRecordParityTests
{
    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task FreshProjectionMatchesPreviousSnapshotTransitions()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var oracle = new SelectedExecutionBackstopState("main-0");
        var epoch = fixture.Now;
        var applied = SelectedExecutionBackstopFixture.Applied with
        {
            Lanes = [new("lane", "selected", [], ["Candidate.X", "Candidate.X"], null)]
        };
        async Task AssertParityAsync()
        {
            var reader = fixture.CreateCountingStore(_ => { });
            Assert.Equal(JsonSerializer.Serialize(oracle), JsonSerializer.Serialize(await reader.ReadAsync()));
        }

        async Task LandAsync(int index, AcceptanceSelectedExecutionRecord? record, params string[] skippedClasses)
        {
            fixture.Now = epoch.AddMinutes(index).ToOffset(TimeSpan.FromHours(-5));
            var goal = $"goal-{index}";
            var commit = $"main-{index}";
            await fixture.Coordinator.NoteLandingAsync(goal, commit, record, $"main-{index - 1}");
            var landing = new SelectedExecutionBackstopLanding(index, goal, commit, record == applied, record is null)
            {
                SkippedClasses = skippedClasses
            };
            oracle = PreviousLandingSnapshot(oracle, landing, fixture.Now);
        }

        for (var index = 1; index <= 205; index++)
        {
            await LandAsync(index, index == 204 ? null : AcceptanceSelectedExecutionRecord.Disabled);
            if (index is 1 or 199 or 200 or 205)
                await AssertParityAsync();
        }

        Assert.Equal(Enumerable.Range(6, 200).Select(ordinal => (long)ordinal), oracle.RangeLandings.Select(landing => landing.Ordinal));
        var unreadableRow = Assert.Single(await fixture.ReadRecordsAsync(), row => row.Operation == "landing-record-unreadable");
        Assert.Equal(SelectedExecutionBackstopStore.LandingId("goal-204", "main-204"), unreadableRow.EventId);

        oracle = new("main-205", CoveredCommit: "main-205", LastLandingOrdinal: 205);
        await fixture.Store.WriteAsync("range-reset", oracle, fixture.Now);
        await AssertParityAsync();

        await LandAsync(206, applied, "Candidate.X");
        await AssertParityAsync();
        var miss = Assert.Single((await fixture.DetectMiss()).Misses);
        oracle = oracle with { OpenMiss = miss };
        await AssertParityAsync();

        Assert.True(await fixture.Items.TryResolveAsync(miss.CorrelationKey, "operator verified fix"));
        await fixture.Service();
        oracle = oracle with { OpenMiss = null };
        await AssertParityAsync();

        oracle = oracle with { Request = new("legacy", "main-205", "main-206", 206, ["goal-206"], fixture.Now) };
        await fixture.Store.WriteAsync("started", oracle, fixture.Now);
        await AssertParityAsync();
        await fixture.Service();
        oracle = oracle with { Request = null };
        await AssertParityAsync();

        var operations = (await fixture.ReadRecordsAsync()).Select(row => row.Operation).ToArray();
        Assert.Equal(new[] { "landing", "gate-miss", "miss-resolved", "legacy-request-cleared" }, operations.TakeLast(4));
    }

    private static SelectedExecutionBackstopState PreviousLandingSnapshot(SelectedExecutionBackstopState state,
        SelectedExecutionBackstopLanding landing, DateTimeOffset recordedAt)
    {
        var retained = state.RangeLandings.Append(landing).TakeLast(200).ToArray();
        var retainedOrdinals = retained.Select(value => value.Ordinal).ToHashSet();
        return state with
        {
            LastLandingOrdinal = landing.Ordinal,
            Landings = retained,
            LandingInstants = state.RecordedLandingInstants.Append(new(landing.Ordinal, recordedAt))
                .Where(instant => retainedOrdinals.Contains(instant.Ordinal)).ToArray()
        };
    }
}
