using Mcg.AgentOrchestrator.Core;
using Xunit;

public sealed class DriverUsageReportScopeTests
{
    [Fact]
    public void SharedLandedGoalCountsOnceAndUnregisteredWindowStaysVisible()
    {
        var start = DateTimeOffset.UnixEpoch;
        var window = new DriverUsageInterval(start, start.AddHours(4));
        var association = new DriverSessionAssociation("release", "first", DriverSurface.ClaudeCode, "source-first",
            Path.Combine(Path.GetTempPath(), "usage.jsonl"), null, new(start.AddHours(1), start.AddHours(2)), null);
        var sessions = new DriverSessionUsage[]
        {
            new("first", association, DriverUsageCoverage.Complete, [], [], []),
            new("second", association with { DriverSessionId = "second", SourceSessionId = "source-second" },
                DriverUsageCoverage.Complete, [], [], [])
        };
        var landed = new DriverUsageLanding("goal", start.AddHours(2), "abc", []);
        var report = DriverUsageReportScope.Create("release", window, sessions,
            [landed, landed with { LandedAt = start.AddHours(3) }, new("outside", window.To, "def", [])],
            [new("first", "goal", start), new("second", "goal", start.AddHours(1)), new("late", "goal", start.AddHours(3))], []);

        Assert.Equal(DriverUsageCoverage.Partial, report.Coverage);
        Assert.Equal(new[] { "first", "second" }, Assert.Single(report.Landings).DriverSessionIds);
        Assert.Equal(new[] { new DriverUsageInterval(start, start.AddHours(1)), new(start.AddHours(2), window.To) },
            report.RegistrationGaps.Select(gap => gap.Span));
    }
}
