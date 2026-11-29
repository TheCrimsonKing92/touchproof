using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ClaudeCodeDriverTranscriptReaderTests
{
    [Fact]
    public void Read_SeparatesCacheFieldsAndExcludesOtherSessionsAndSidechains()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var path = Path.Combine(fixture.Workspace.RootDirectory, "claude.jsonl");
        File.WriteAllLines(path,
        [
            """{"type":"assistant","sessionId":"direct","isSidechain":false,"timestamp":"2026-11-26T12:00:00.123Z","version":"test-version","message":{"model":"alias","id":"m1","usage":{"input_tokens":10,"cache_read_input_tokens":2,"cache_creation_input_tokens":3,"output_tokens":4}}}""",
            """{"type":"assistant","sessionId":"direct","isSidechain":true,"timestamp":"2026-11-26T12:00:00.123Z","message":{"id":"sidechain","usage":{"input_tokens":200}}}""",
            """{"type":"assistant","sessionId":"foreign","isSidechain":false,"timestamp":"2026-11-26T12:00:00.123Z","message":{"id":"foreign","usage":{"input_tokens":200}}}"""
        ]);
        var at = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        var collection = ClaudeCodeDriverTranscriptReader.Read(new("context", "driver", DriverSurface.ClaudeCode, "direct", path,
            null, new(at, at.AddMinutes(1)), null));

        var record = Assert.Single(collection.Observations);
        Assert.Equal("m1", record.RecordKey);
        Assert.Equal(TimeSpan.FromMilliseconds(1), record.Precision);
        Assert.Equal(new(10, 2, 3, 4, null), record.Tokens);
        Assert.Equal("test-version", collection.SourceVersion);
        Assert.Contains("excluded 2 assistant records", Assert.Single(collection.Limitations));
    }

    [Theory]
    [InlineData("2026-11-26T12:00:00.99999999Z")]
    [InlineData("2026-11-26T13:00:00.999999999+01:00")]
    public void Read_SubTickTimestampBelongsToEarlierWindow(string timestamp)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var path = Path.Combine(fixture.Workspace.RootDirectory, "claude.jsonl");
        File.WriteAllText(path, $$"""{"type":"assistant","sessionId":"direct","isSidechain":false,"timestamp":"{{timestamp}}","message":{"model":"alias","id":"m1","usage":{"input_tokens":10} } }""");
        var boundary = new DateTimeOffset(2026, 11, 26, 12, 0, 1, TimeSpan.Zero);
        var earlier = new DriverUsageInterval(boundary.AddTicks(-1), boundary);
        var later = new DriverUsageInterval(boundary, boundary.AddTicks(1));
        var session = new DriverSessionAssociation("context", "driver", DriverSurface.ClaudeCode, "direct", path, null,
            new(earlier.From, later.To), null);

        var collection = ClaudeCodeDriverTranscriptReader.Read(session);
        var record = Assert.Single(collection.Observations);
        Assert.Equal(TimeSpan.FromTicks(1), record.Precision);
        var before = DriverUsageReconciler.Reconcile("id", session, earlier, collection);
        var after = DriverUsageReconciler.Reconcile("id", session, later, collection);
        Assert.Empty(after.Segments);
        Assert.Equal(DriverUsageCoverage.Unavailable, after.Coverage);
        Assert.Equal(10, Assert.Single(before.Segments).Tokens.Input);
    }
}
