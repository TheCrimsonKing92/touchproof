using Site = WorktreeStatusScannerParityTests.Site;
using Scenario = WorktreeStatusScannerParityTests.Scenario;

public sealed class WorktreeStatusScannerDeclineFallbackTests
{
    public static TheoryData<Site> Cases()
    {
        var rows = new TheoryData<Site>();
        foreach (var site in Enum.GetValues<Site>()) rows.Add(site);
        return rows;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ForcedDecline_UsesOriginalStatusResult(Site site) =>
        WorktreeStatusScannerParityTests.Verify(site, Scenario.Modified, force: true);
}
