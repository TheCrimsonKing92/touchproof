using Mcg.AgentOrchestrator.Core;
using Xunit;

public sealed class DriverUsageReconcilerTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly TimeSpan Precision = TimeSpan.FromMilliseconds(1);

    [Fact]
    public void PerRecord_CountsOnceAndKeepsNonOverlappingTokenFields()
    {
        var from = Start.AddSeconds(1);
        var to = Start.AddSeconds(2).Add(Precision);
        var scope = new DriverUsageInterval(from, to);
        var first = PerRecord("first", 1, 1);
        var result = DriverUsageReconciler.Reconcile("id", Session(DriverSurface.ClaudeCode), scope,
            new([first, first with { Line = 2 }, PerRecord("second", 3, 2)], []));

        Assert.Equal(DriverUsageCoverage.Complete, result.Coverage);
        Assert.Empty(result.Gaps);
        Assert.Equal(2, result.Segments.Count);
        Assert.All(result.Segments, segment =>
        {
            Assert.Equal(10, segment.Tokens.FreshInput(DriverSurface.ClaudeCode));
            Assert.Equal(24, segment.Tokens.Combined(DriverSurface.ClaudeCode));
            Assert.Null(segment.Tokens.Reasoning);
        });
    }

    [Fact]
    public void Fork_ExcludesInheritedMessageIdsAndSuppressesUnresolvedLineage()
    {
        var session = Session(DriverSurface.ClaudeCode) with { ParentSourceSessionId = "parent" };
        var collection = new DriverUsageCollection([PerRecord("parent-record", 1, 1), PerRecord("child-record", 2, 2)], []);
        var resolved = DriverUsageReconciler.Reconcile("child", session, session.Interval, collection,
            new HashSet<string>(StringComparer.Ordinal) { "parent-record" });
        Assert.Equal(Start.AddSeconds(2), Assert.Single(resolved.Segments).Span.From);

        var unresolved = DriverUsageReconciler.Reconcile("child", session, session.Interval, collection);
        Assert.Equal(DriverUsageCoverage.Unavailable, unresolved.Coverage);
        Assert.Empty(unresolved.Segments);
        Assert.Contains("lineage", Assert.Single(unresolved.Limitations));
    }

    [Fact]
    public void Cumulative_UsesVerifiedDeltasAcrossRepeatedSnapshotsAndRetainsOverlapSemantics()
    {
        var session = Session(DriverSurface.CodexCli);
        var baseline = Snapshot("initial", 1, 1, 100, 100);
        var result = DriverUsageReconciler.Reconcile("id", session, session.Interval,
            new([baseline, baseline with { Line = 2 }, Snapshot("next", 3, 2, 250, 150)], []));

        Assert.Equal(DriverUsageCoverage.Partial, result.Coverage);
        Assert.Contains(result.Gaps, gap => gap.Reason == "initial cumulative snapshot is unallocated");
        var tokens = Assert.Single(result.Segments).Tokens;
        Assert.Equal(150, tokens.Input);
        Assert.Equal(135, tokens.FreshInput(DriverSurface.CodexCli));
        Assert.Equal(15, tokens.Reasoning);
        Assert.Equal(180, tokens.Combined(DriverSurface.CodexCli));
        Assert.Null((tokens with { CacheWrite = 4 }).Combined(DriverSurface.CodexCli));
    }

    [Fact]
    public void Cumulative_LeavesModelTransitionsResetsAndBoundaryDeltasUnallocated()
    {
        var session = Session(DriverSurface.CodexDesktop);
        var observations = new DriverUsageCollection([
            Snapshot("initial", 1, 1, 100, 100), Snapshot("boundary", 2, 3, 150, 50),
            Snapshot("switch", 3, 4, 200, 50) with { Model = "new-alias" },
            Snapshot("reset", 4, 5, 50, 50) with { Model = "new-alias" },
            Snapshot("resumed", 5, 6, 100, 50) with { Model = "new-alias" }], []);
        var result = DriverUsageReconciler.Reconcile("id", session, new(Start.AddSeconds(2), Start.AddSeconds(7)), observations);
        Assert.Equal("new-alias", Assert.Single(result.Segments).Model);
        Assert.Contains(result.Gaps, gap => gap.Reason.Contains("boundary", StringComparison.Ordinal));
        Assert.Contains(result.Gaps, gap => gap.Reason.Contains("model transition", StringComparison.Ordinal));
        Assert.Contains(result.Gaps, gap => gap.Reason.Contains("reset", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingOrMixedUsage_HasNoMeasuredCounts()
    {
        var session = Session(DriverSurface.ClaudeCode);
        var missing = DriverUsageReconciler.Reconcile("id", session, session.Interval, null);
        Assert.Equal(DriverUsageCoverage.Unavailable, missing.Coverage);
        Assert.Empty(missing.Segments);
        Assert.Equal(session.Interval, Assert.Single(missing.Gaps).Span);

        var mixed = DriverUsageReconciler.Reconcile("id", session with { MixedActivity = true }, session.Interval,
            new([PerRecord("a", 1, 1)], []));
        Assert.Equal(DriverUsageCoverage.Unavailable, mixed.Coverage);
        Assert.Empty(mixed.Segments);
        Assert.Contains("mixed", Assert.Single(mixed.Limitations));
    }

    [Fact]
    public void SharedIdentityWithNoEstablishedLineage_OnlyAllocatesUnambiguousRecords()
    {
        var session = Session(DriverSurface.ClaudeCode);
        var result = DriverUsageReconciler.Reconcile("id", session, session.Interval,
            new([PerRecord("shared", 1, 1), PerRecord("unique", 2, 2)], []),
            unresolvedRecordKeys: new HashSet<string>(StringComparer.Ordinal) { "shared" });

        Assert.Equal(DriverUsageCoverage.Partial, result.Coverage);
        Assert.Equal(Start.AddSeconds(2), Assert.Single(result.Segments).Span.From);
        Assert.Contains(result.Gaps, gap => gap.Reason.Contains("unrelated registered source session", StringComparison.Ordinal));
    }

    private static DriverSessionAssociation Session(DriverSurface surface) => new("context", "session", surface, "source",
        Path.Combine(Path.GetTempPath(), "usage.jsonl"), "registered-alias", new(Start, Start.AddSeconds(10)), null);

    private static DriverUsageObservation PerRecord(string key, long line, int second) =>
        new(key, line, Start.AddSeconds(second), Precision, "model-alias", new(10, 3, 4, 7, null));

    private static DriverUsageObservation Snapshot(string key, long line, int second, long total, long last) =>
        new(key, line, Start.AddSeconds(second), Precision, "model-alias", Counts(total), Cumulative: true, LastUsage: Counts(last));

    private static DriverTokenCounts Counts(long input) => new(input, input / 10, 0, input / 5, input / 10);
}
