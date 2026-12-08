using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

public sealed class AcceptanceSelectedCostSummaryLineTests
{
    [Fact]
    public void BatchReportEmitsOneSummaryWithDistinctClassCountsAndAllExecutableLanes()
    {
        Check[] checks =
        [
            new() { Name = "measured", SelectedCosts = new(new Dictionary<string, double> { ["A"] = 500 }, SingleGroup: true) },
            new() { Name = "fallback", SelectedCosts = new(new Dictionary<string, double> { ["B"] = 400 },
                SingleGroup: true, FallbackClasses: new HashSet<string>(StringComparer.Ordinal) { "B" }) },
            new() { Name = "mixed", SelectedCosts = new(new Dictionary<string, double> { ["A"] = 500, ["C"] = 50, ["D"] = 5 },
                FallbackClasses: new HashSet<string>(StringComparer.Ordinal) { "D" }) },
            new() { Name = "whole lane" }
        ];
        var lines = new List<string>();
        using (var report = new AcceptanceLaneDurationStore.BatchReport(checks, executableLaneCount: 5, _ => null, lines.Add))
        {
            Assert.StartsWith("SELECTED_COST ", Assert.Single(lines));
        }

        Assert.Equal("SELECTED_COST selected=4 measured=2 fallback=2 lanes=5 fallback_oversized=1",
            Assert.Single(lines, line => line.StartsWith("SELECTED_COST ", StringComparison.Ordinal)));
        Assert.Equal(4, lines.Count(line => line.StartsWith("LANE_DURATION ", StringComparison.Ordinal)));
    }
}
