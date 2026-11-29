using Mcg.AgentOrchestrator.Core;
using Scenario = SoloRepairFindingRetirementTests.Scenario;

public sealed class SoloRepairFindingRecheckReplayTests
{
    [Fact]
    public void MainMoveStartsOnlyThreeAffectedRechecksOfTwentyRetainedFindings()
    {
        using var scenario = new Scenario();
        int[] findingsPerCandidate = [1, 1, 1, 5, 2, 1, 1, 1, 6, 1];
        var findings = findingsPerCandidate.SelectMany((count, candidate) => Enumerable.Range(0, count)
            .Select(index => scenario.Finding((candidate + 1).ToString("x").PadLeft(40, '0'), $"gate-{candidate}") with
            {
                Identity = $"Sample.Tests.Group{candidate}Test{index}.Fails"
            })).ToArray();
        var sources = findings.ToDictionary(finding => ClassOf(finding.Identity),
            finding => (IReadOnlyList<string>)[$"tests/Sample.Tests/{ClassOf(finding.Identity)}.cs"], StringComparer.Ordinal);
        string[] touched = ["Sample.Tests.Group3Test1", "Sample.Tests.Group8Test4", "Sample.Tests.Group9Test0"];
        scenario.Scope = new(true, ["src/Changed.cs"], ReverseDependencyTestSelection.Resolved(touched.Take(2)), sources);
        scenario.Retain(findings);

        scenario.Advance();
        Assert.Equal(20, scenario.Launches.Count);
        Assert.Equal(findings.Select(finding => finding.Key).Order(), scenario.Launches.Select(check => check.Finding.Key).Order());
        var receipts = scenario.Launches.ToDictionary(check => check.Finding.Key, check => check.Key);
        scenario.CompletePassingChecks();
        scenario.Advance();
        Assert.Equal(18, scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value).Count);
        Assert.Equal(1, scenario.ScopeReads);

        scenario.MoveMain();
        scenario.Scope = scenario.Scope with { Selection = ReverseDependencyTestSelection.Resolved(touched) };
        Assert.True(scenario.AdmissionDeclined());
        scenario.Advance();

        var rechecks = scenario.Launches.Skip(20).ToArray();
        Assert.Equal(3, rechecks.Length);
        Assert.Equal(touched, rechecks.Select(check => ClassOf(check.Finding.Identity)).Order(StringComparer.Ordinal));
        Assert.All(rechecks, check => Assert.Equal(scenario.Main, check.BaselineSha));
        var retired = scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value);
        Assert.Equal(17, retired.Count);
        Assert.All(retired, row => Assert.Equal(receipts[row.Finding.Key], row.SupersedingAttempt));
        Assert.Equal(2, scenario.ScopeReads);
    }

    private static string ClassOf(string identity) => identity[..identity.LastIndexOf('.')];
}
