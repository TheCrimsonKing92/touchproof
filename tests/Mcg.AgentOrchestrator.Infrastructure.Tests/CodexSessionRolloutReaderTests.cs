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
}
