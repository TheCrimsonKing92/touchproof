using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Scenario = SoloRepairFindingRetirementTests.Scenario;

public sealed class SoloRepairFindingRecheckReplayTests
{
    private const string Candidate = "candidate-1";
    private const string Main = "main-1";

    [Theory]
    [InlineData("candidate-2", Main)]
    [InlineData(Candidate, "main-2")]
    public void AlternatingGoalsReuseScopeUntilTheirRevisionPairChanges(string nextCandidate, string nextMain)
    {
        var memo = new SoloRepairRecheckScopeMemo();
        var first = GoalId.New();
        var second = GoalId.New();
        var reads = new Dictionary<GoalId, int>();
        SoloRepairRecheckScope Read(GoalId goal, string candidate, string main) => memo.Read(goal, candidate, main, () =>
        {
            reads[goal] = reads.GetValueOrDefault(goal) + 1;
            return SoloRepairRecheckScope.Unknown with { DiffKnown = true };
        });

        var firstScope = Read(first, Candidate, Main);
        var secondScope = Read(second, Candidate, Main);
        Assert.Same(firstScope, Read(first, Candidate, Main));
        Assert.Same(secondScope, Read(second, Candidate, Main));
        Assert.Equal(1, reads[first]);
        Assert.Equal(1, reads[second]);

        var replacement = Read(first, nextCandidate, nextMain);
        Assert.NotSame(firstScope, replacement);
        Assert.Same(secondScope, Read(second, Candidate, Main));
        Assert.Same(replacement, Read(first, nextCandidate, nextMain));
        Assert.Equal(2, reads[first]);
        Assert.Equal(1, reads[second]);

        Assert.NotSame(firstScope, Read(first, Candidate, Main));
        Assert.Equal(3, reads[first]);
    }

    [Fact]
    public void UnchangedPairReusesNonSuppressingScopeAcrossAdvances()
    {
        using var scenario = new Scenario();
        var finding = scenario.Finding(scenario.Candidate, "current");
        scenario.Scope = SoloRepairRecheckScope.Unknown with { DiffKnown = true };
        scenario.Retain(finding);
        scenario.Advance();
        Assert.Single(scenario.Launches);
        scenario.CompletePassingChecks();
        scenario.Advance();
        Assert.Single(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));

        scenario.MoveMain();
        scenario.Scope = scenario.Scope with { ChangedPaths = ["src/Changed.cs"] };
        Assert.False(scenario.Scope.CanSuppress);
        var readsBefore = scenario.ScopeReads;
        scenario.Advance();
        Assert.Equal(readsBefore + 1, scenario.ScopeReads);
        Assert.Equal(finding.Key, Assert.Single(scenario.Launches.Skip(1)).Finding.Key);

        scenario.CompletePassingChecks();
        scenario.Advance();
        Assert.Equal(readsBefore + 1, scenario.ScopeReads);
        Assert.Empty(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));
    }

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
