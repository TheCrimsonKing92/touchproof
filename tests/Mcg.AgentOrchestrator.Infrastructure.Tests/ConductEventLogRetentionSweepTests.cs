using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: rotation, sweep inputs, clock, and handles are fixture-owned.
public sealed class ConductEventLogRetentionSweepTests
{
    [Fact]
    public void RotationKeepsAllGenerationsAndSweepAppliesTheFourteenDayBoundary()
    {
        using var fixture = new RetentionReclaimFixture();
        var active = Path.Combine(fixture.LogDirectory, ConductEventLogWriter.CurrentFileName);
        var writer = new ConductEventLogWriter(active, maxBytes: 1, utcNow: () => RetentionReclaimFixture.Now);
        for (var i = 0; i < 12; i++) writer.Append("retention-test", null, $"event={i}");
        var generations = Directory.GetFiles(fixture.LogDirectory, "conduct-events-*.log");
        Assert.Equal(11, generations.Length);
        var cutoff = RetentionReclaimFixture.Now.AddDays(-14).UtcDateTime;
        var expired = generations[..5];
        var retained = generations[5..];
        foreach (var path in expired) File.SetLastWriteTimeUtc(path, cutoff.AddSeconds(-1));
        foreach (var path in retained) File.SetLastWriteTimeUtc(path, cutoff.AddSeconds(1));
        File.SetLastWriteTimeUtc(retained[0], cutoff);
        File.SetLastWriteTimeUtc(active, cutoff.AddDays(-1));
        var changeStream = fixture.WriteAgedFile(Path.Combine(fixture.LogDirectory, "change-stream-20260801000000.log"), 30);

        var result = fixture.Run();

        Assert.False(result.Failed);
        var generationDecisions = result.Decisions.Where(decision =>
            decision.Reason.StartsWith("conduct-event-generation-", StringComparison.Ordinal)).ToArray();
        Assert.Equal(generations.Length, generationDecisions.Length);
        foreach (var path in expired)
        {
            Assert.False(File.Exists(path));
            var decision = Assert.Single(generationDecisions, decision => decision.Path == path);
            Assert.Equal(EvidenceRetentionAction.Deleted, decision.Action);
            Assert.Equal("conduct-event-generation-past-age", decision.Reason);
        }
        foreach (var path in retained)
        {
            Assert.True(File.Exists(path));
            var decision = Assert.Single(generationDecisions, decision => decision.Path == path);
            Assert.Equal(EvidenceRetentionAction.Preserved, decision.Action);
            Assert.Equal("conduct-event-generation-within-age", decision.Reason);
        }
        Assert.True(File.Exists(active));
        Assert.True(File.Exists(changeStream));
        Assert.DoesNotContain(result.Decisions, decision => decision.Path == active || decision.Path == changeStream);
    }

    [Fact]
    public void SweepDefersLockedGenerationAndContinuesWithLaterFile()
    {
        using var fixture = new RetentionReclaimFixture();
        var locked = fixture.WriteAgedFile(Path.Combine(fixture.LogDirectory, "conduct-events-20260801000000.log"), 30);
        var deletable = fixture.WriteAgedFile(Path.Combine(fixture.LogDirectory, "conduct-events-20260802000000.log"), 29);
        using var handle = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.ThrowsAny<IOException>(() => File.ReadAllText(locked));

        var result = fixture.Run();

        Assert.False(result.Failed);
        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(deletable));
        var deferred = Assert.Single(result.Decisions, decision => decision.Path == locked);
        Assert.Equal(EvidenceRetentionAction.DeferredLocked, deferred.Action);
        Assert.Equal("conduct-event-generation-delete-failed", deferred.Reason);
        Assert.Equal(nameof(IOException), deferred.FailureExceptionType);
        var deleted = Assert.Single(result.Decisions, decision => decision.Path == deletable);
        Assert.Equal(EvidenceRetentionAction.Deleted, deleted.Action);
    }
}
