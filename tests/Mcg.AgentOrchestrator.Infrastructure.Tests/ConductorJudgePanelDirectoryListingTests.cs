using System.Text;
using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: the listing, producer mutations and cursor state are scoped to each fixture.
public sealed class ConductorJudgePanelDirectoryListingTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact]
    public void UnchangedProducersOpenNoFiles()
    {
        using var h = new PanelIncrementalTestFixture();
        var (sources, baseline) = SeedProducers(h);
        Assert.Equal(2, h.Reads.DirectoryListings);
        Assert.Equal(4, h.Reads.FileOpens);
        Assert.Equal(4, h.Reads.ParsedLines);
        foreach (var path in ProducerPaths(h))
            Assert.Contains(path, baseline.Cursors.Keys);

        h.Reads.Reset();
        var idle = sources.ReadSince(baseline);

        Assert.Equal(2, h.Reads.DirectoryListings);
        Assert.Equal(0, h.Reads.FileOpens);
        Assert.Equal(0, h.Reads.EventLines);
        Assert.Equal(0, h.Reads.ParsedLines);
        Assert.Empty(idle.Triggers);
        Assert.False(idle.Changed);
        AssertCursorsEqual(baseline, idle.State);
    }

    [Fact]
    public void AppendOpensOnlyTheChangedTimeline()
    {
        using var h = new PanelIncrementalTestFixture();
        var (sources, baseline) = SeedProducers(h);
        h.Escalate(2, "PRE_TESTER_RED_LOOP");

        AssertTimelineChange(h, sources, baseline, h.TimelinePath, $"goal-event:{h.Fixture.GoalId}:2");
    }

    [Fact]
    public void TruncationRestartsOnlyTheChangedTimeline()
    {
        using var h = new PanelIncrementalTestFixture();
        h.Escalate(2, "PRE_TESTER_RED_LOOP");
        var (sources, baseline) = SeedProducers(h);
        File.WriteAllText(h.TimelinePath, h.Line(1, "PRE_REVIEW_RED_UNCHANGED_CANDIDATE") + "\n");
        Assert.True(new FileInfo(h.TimelinePath).Length < baseline.Cursors[h.TimelinePath].Length);

        AssertTimelineChange(h, sources, baseline, h.TimelinePath, $"goal-event:{h.Fixture.GoalId}:1");
    }

    [Fact]
    public void ReplacementWithChangedWriteTimeRestartsOnlyTheChangedTimeline()
    {
        using var h = new PanelIncrementalTestFixture();
        var (sources, baseline) = SeedProducers(h);
        var replacement = h.TimelinePath + ".replacement";
        File.WriteAllText(replacement, h.Line(2, "PRE_TESTER_RED_LOOP") + "\n");
        File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(h.TimelinePath).AddMinutes(1));
        File.Move(replacement, h.TimelinePath, overwrite: true);
        Assert.NotEqual(baseline.Cursors[h.TimelinePath].WriteTicks, File.GetLastWriteTimeUtc(h.TimelinePath).Ticks);

        AssertTimelineChange(h, sources, baseline, h.TimelinePath, $"goal-event:{h.Fixture.GoalId}:2");
    }

    [Fact(Skip = "Windows directory entries expose the file ID", SkipUnless = nameof(IsWindows))]
    public void ReplacementWithPreservedMetadataRestartsOnlyTheChangedTimeline()
    {
        using var h = new PanelIncrementalTestFixture();
        var (sources, baseline) = SeedProducers(h);
        var previous = baseline.Cursors[h.TimelinePath];
        var replacement = h.TimelinePath + ".replacement";
        var original = File.ReadAllText(h.TimelinePath);
        File.WriteAllText(replacement, original.Replace("\"cursor\":1", "\"cursor\":2", StringComparison.Ordinal));
        File.SetCreationTimeUtc(replacement, new DateTime(previous.CreationTicks, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(replacement, new DateTime(previous.WriteTicks, DateTimeKind.Utc));
        File.Move(replacement, h.TimelinePath, overwrite: true);
        var info = new FileInfo(h.TimelinePath);
        Assert.Equal((previous.Length, previous.WriteTicks, previous.CreationTicks),
            (info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks));

        var cursor = AssertTimelineChange(h, sources, baseline, h.TimelinePath, $"goal-event:{h.Fixture.GoalId}:2");
        Assert.NotEqual(previous.Identity, cursor.Identity);
    }

    [Fact]
    public void NewTimelineOpensWhileExistingProducersStayClosed()
    {
        using var h = new PanelIncrementalTestFixture();
        var (sources, baseline) = SeedProducers(h);
        h.Fixture.Timeline(2, h.Text("PRE_TESTER_RED_LOOP"), goalId: "new-goal");

        AssertTimelineChange(h, sources, baseline, Path.Combine(h.Fixture.Events, "new-goal.jsonl"),
            "goal-event:new-goal:2");
    }

    [Fact]
    public void ConductRotationOpensOnlyTheActiveAndRotatedLogs()
    {
        using var h = new PanelIncrementalTestFixture();
        var (sources, baseline) = SeedProducers(h);
        var active = h.Fixture.Panel.ConductPath;
        var rotated = Path.Combine(h.Fixture.Panel.Root, "conduct-events-20300101.log");
        File.Move(active, rotated);
        h.Fixture.Panel.Time.UtcNow += TimeSpan.FromSeconds(1);
        h.Fixture.Conduct("goal-escalation", h.Text("PRE_TESTER_RED_LOOP"));

        h.Reads.Reset();
        var batch = sources.ReadSince(baseline);

        Assert.Equal(2, h.Reads.FileOpens);
        Assert.Equal(2, h.Reads.EventLines);
        Assert.Equal(2, h.Reads.ParsedLines);
        Assert.Equal(baseline.Cursors[active], batch.State.Cursors[rotated]);
        Assert.NotEqual(baseline.Cursors[active], batch.State.Cursors[active]);
        var expected = h.Fixture.Sources.Read().Where(trigger =>
            trigger.TriggerId.StartsWith("conduct-event:", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, expected.Length);
        Assert.Equivalent(expected, batch.Triggers, strict: true);
        AssertCursorsEqual(sources.ReadSince(PanelSourceState.Empty()).State, batch.State);
    }

    [Fact]
    public void TornTimelineIsObservedAndOnlyConsumedAfterCompletion()
    {
        using var h = new PanelIncrementalTestFixture();
        var (sources, baseline) = SeedProducers(h);
        var torn = h.Line(2, "PRE_TESTER_RED_LOOP");
        File.AppendAllText(h.TimelinePath, torn);
        h.Reads.Reset();

        var pending = sources.ReadSince(baseline);

        Assert.Equal(1, h.Reads.FileOpens);
        Assert.Equal(1, h.Reads.EventLines);
        Assert.Equal(0, h.Reads.ParsedLines);
        Assert.Empty(pending.Triggers);
        var old = baseline.Cursors[h.TimelinePath];
        var cursor = pending.State.Cursors[h.TimelinePath];
        Assert.Equal(old.Offset, cursor.Offset);
        Assert.Equal(old.Offset + Encoding.UTF8.GetByteCount(torn), cursor.Length);

        h.Reads.Reset();
        var idle = sources.ReadSince(pending.State);
        Assert.Equal(0, h.Reads.FileOpens);
        Assert.Equal(0, h.Reads.EventLines);
        Assert.Empty(idle.Triggers);
        AssertCursorsEqual(pending.State, idle.State);

        File.AppendAllText(h.TimelinePath, "\n");
        var completed = AssertTimelineChange(h, sources, idle.State, h.TimelinePath, $"goal-event:{h.Fixture.GoalId}:2");
        Assert.Equal(cursor.Length + 1, completed.Offset);
    }

    [Theory(Skip = "Win32 directory records and handle IDs", SkipUnless = nameof(IsWindows))]
    [InlineData(false)]
    [InlineData(true)]
    public void ListingMetadataMatchesTheOpenHandle(bool useFallback)
    {
        using var h = new PanelIncrementalTestFixture();
        h.Escalate(1);
        var directory = h.Fixture.Events;
        var name = Path.GetFileName(h.TimelinePath);
        bool Matches(string candidate) => string.Equals(name, candidate, StringComparison.Ordinal);

        PanelProducerFileEntry entry;
        if (useFallback)
        {
            using var directoryHandle = PanelProducerDirectoryListing.OpenWindowsDirectory(directory);
            Assert.False(directoryHandle.IsInvalid);
            entry = Assert.Single(PanelProducerDirectoryListing.ReadWindowsEntries(
                directoryHandle, directory, Matches, new byte[64 * 1024], usesExtendedId: false)!);
        }
        else
        {
            entry = Assert.Single(PanelProducerDirectoryListing.List(directory, Matches));
        }

        Assert.Equal(h.TimelinePath, entry.Path);
        if (useFallback) Assert.False(entry.UsesExtendedId);
        var info = new FileInfo(entry.Path);
        Assert.Equal((info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks),
            (entry.Length, entry.WriteTicks, entry.CreationTicks));
        using var handle = File.OpenHandle(entry.Path);
        Assert.Equal(PanelProducerWindowsIdentity.ReadFile(handle, entry.UsesExtendedId), entry.Identity);
    }

    private static (ConductorJudgePanelTriggerSources Sources, PanelSourceState Baseline) SeedProducers(
        PanelIncrementalTestFixture h)
    {
        h.Escalate(1);
        h.Fixture.Timeline(1, "ordinary progress", eventType: "GoalCreated", goalId: "sibling-1");
        h.Fixture.Timeline(1, "ordinary progress", eventType: "GoalCreated", goalId: "sibling-2");
        h.Fixture.Conduct("goal-escalation", h.Text("PRE_REVIEW_RED_UNCHANGED_CANDIDATE"));
        var f = h.Fixture;
        var sources = new ConductorJudgePanelTriggerSources(f.Events, f.Panel.ConductPath, f.Author, f.Cohort, f.State)
            { Reads = h.Reads };
        return (sources, sources.ReadSince(PanelSourceState.Empty()).State);
    }

    private static string[] ProducerPaths(PanelIncrementalTestFixture h) =>
        [h.TimelinePath, Path.Combine(h.Fixture.Events, "sibling-1.jsonl"),
            Path.Combine(h.Fixture.Events, "sibling-2.jsonl"), h.Fixture.Panel.ConductPath];

    private static PanelSourceCursor AssertTimelineChange(PanelIncrementalTestFixture h,
        ConductorJudgePanelTriggerSources sources, PanelSourceState baseline, string changedPath, string triggerId)
    {
        h.Reads.Reset();
        var batch = sources.ReadSince(baseline);

        Assert.Equal(1, h.Reads.FileOpens);
        Assert.Equal(1, h.Reads.EventLines);
        Assert.Equal(1, h.Reads.ParsedLines);
        var trigger = Assert.Single(batch.Triggers);
        var expected = Assert.Single(h.Fixture.Sources.Read(), item => item.TriggerId == triggerId);
        Assert.Equivalent(expected, trigger, strict: true);
        foreach (var path in ProducerPaths(h).Where(path => path != changedPath))
            Assert.Equal(baseline.Cursors[path], batch.State.Cursors[path]);
        AssertCursorsEqual(sources.ReadSince(PanelSourceState.Empty()).State, batch.State);
        return batch.State.Cursors[changedPath];
    }

    private static void AssertCursorsEqual(PanelSourceState expected, PanelSourceState actual) =>
        Assert.Equal(expected.Cursors.OrderBy(entry => entry.Key, StringComparer.Ordinal),
            actual.Cursors.OrderBy(entry => entry.Key, StringComparer.Ordinal));
}
