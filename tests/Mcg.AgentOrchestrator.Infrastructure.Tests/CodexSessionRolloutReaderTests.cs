using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class CodexSessionRolloutReaderTests
{
    [Fact]
    public void Read_RequiresMatchingSurfaceAndKeepsTimestampModelAndSnapshotProvenance()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var path = Path.Combine(fixture.Workspace.RootDirectory, "codex.jsonl");
        const string snapshot = """{"timestamp":"2026-11-26T12:00:00.123456Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":12,"cached_input_tokens":3,"output_tokens":4,"reasoning_output_tokens":2},"last_token_usage":{"input_tokens":5,"output_tokens":1}}}}""";
        File.WriteAllLines(path,
        [
            """{"type":"session_meta","payload":{"id":"source","originator":"codex-tui","source":"cli","cli_version":"test-version"}}""",
            """{"type":"turn_context","payload":{"model":"model-alias"}}""",
            snapshot,
            snapshot
        ]);
        var at = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        var session = new DriverSessionAssociation("context", "driver", DriverSurface.CodexCli, "source", path, null,
            new(at, at.AddMinutes(1)), null);
        var collection = CodexSessionRolloutReader.Read(session);
        Assert.Equal("codex-tui", collection.Originator);
        Assert.Empty(collection.Limitations);
        Assert.Equal(2, collection.Observations.Count);
        Assert.Single(collection.Observations.Select(record => record.RecordKey).Distinct());
        Assert.All(collection.Observations, record =>
        {
            Assert.True(record.Cumulative);
            Assert.Equal("model-alias", record.Model);
            Assert.Equal(TimeSpan.FromTicks(10), record.Precision);
            Assert.Equal(new(12, 3, null, 4, 2), record.Tokens);
            Assert.Equal(5, record.LastUsage?.Input);
        });

        var foreignSurface = CodexSessionRolloutReader.Read(session with { Surface = DriverSurface.CodexDesktop });
        Assert.Empty(foreignSurface.Observations);
        Assert.Contains("does not corroborate", Assert.Single(foreignSurface.Limitations));
    }

    [Fact]
    public void Read_ResumedSessionCountsOverlappingHistoryOnce()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var path = Path.Combine(fixture.Workspace.RootDirectory, "codex.jsonl");
        const string header = """{"type":"session_meta","payload":{"id":"source","originator":"codex-tui","source":"cli"}}""";
        const string context = """{"type":"turn_context","payload":{"model":"model-alias"}}""";
        var baseline = Snapshot(0, 100, 20, 100, 20);
        var beforeResume = Snapshot(1, 105, 22, 5, 2);
        File.WriteAllLines(path, [header, context, baseline, beforeResume, header, context, baseline, beforeResume,
            Snapshot(2, 112, 25, 7, 3)]);
        var at = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        var session = new DriverSessionAssociation("context", "driver", DriverSurface.CodexCli, "source", path, null,
            new(at, at.AddSeconds(3)), null);
        var collection = CodexSessionRolloutReader.Read(session);
        Assert.Equal(5, collection.Observations.Count);
        Assert.Empty(collection.Limitations);

        var usage = DriverUsageReconciler.Reconcile("id", session, session.Interval, collection);
        Assert.Equal("initial cumulative snapshot is unallocated", Assert.Single(usage.Gaps).Reason);
        Assert.Collection(usage.Segments,
            before =>
            {
                Assert.Equal(at, before.Span.From);
                Assert.Equal(5, before.Tokens.Input);
                Assert.Equal(2, before.Tokens.Output);
            },
            after =>
            {
                Assert.Equal(at.AddSeconds(1), after.Span.From);
                Assert.Equal(7, after.Tokens.Input);
                Assert.Equal(3, after.Tokens.Output);
            });

        static string Snapshot(int second, int input, int output, int lastInput, int lastOutput) =>
            $$"""{"timestamp":"2026-11-26T12:00:0{{second}}Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":{{input}},"output_tokens":{{output}} },"last_token_usage":{"input_tokens":{{lastInput}},"output_tokens":{{lastOutput}} } } } }""";
    }
}
