using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;
using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using Worktree = FocusedEvidenceUnexecutedClassCauseTests.Worktree;

public sealed class FocusedEvidenceDeferredByDesignClassTests
{
    private const string HostTrait = """[Xunit.Trait("Category", "LocalHostOnly")]""";
    private static readonly FindingEvidenceSelection Probe = new("Infrastructure.Tests", "ProbeTests");

    [Fact]
    public void AllSkippedBesidePassedClassLeavesNoRemainder()
    {
        var plan = Compare();

        Assert.Empty(plan.Checks);
        Assert.Equal(Probe, Assert.Single(plan.Deferred!));
        var line = Assert.Single(plan.AppendSummary("existing summary").Split(Environment.NewLine),
            line => line.Contains("Infrastructure.Tests:ProbeTests", StringComparison.Ordinal));
        Assert.Contains("skipped-by-design", line);
        Assert.DoesNotContain("acceptance gate", line, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("", "NotExecuted")]
    [InlineData(HostTrait, null)]
    [InlineData("", null)]
    [InlineData("""[Xunit.Trait("Category", "Other")]""", "NotExecuted")]
    public void MissingRowOrIncompleteProofKeepsRemainder(string secondTrait, string? outcome)
    {
        AssertUndemonstrated(Compare(secondTrait: secondTrait, outcome: outcome));
    }

    [Fact]
    public void AmbiguousSelectorKeepsRemainder()
    {
        AssertUndemonstrated(Compare(ambiguous: true));
    }

    [Fact]
    public void MissingTrxKeepsRemainder()
    {
        var plan = Compare(missingTrx: true);

        Assert.Empty(plan.Deferred!);
        Assert.Contains(Probe, Assert.Single(plan.Checks).UndemonstratedSelections!);
    }

    [Fact]
    public void UnreadableCheckoutSourceKeepsRemainder()
    {
        AssertUndemonstrated(Compare(ancestors: "public class Parent : System.IDisposable { public void Dispose() {} }",
            lockCheckoutSource: true));
    }

    [Fact]
    public void PassedRowDemonstratesExecutionEvenWithASkip()
    {
        var plan = Compare(outcome: "Passed");

        Assert.Empty(plan.Checks);
        Assert.Empty(plan.Deferred!);
        Assert.DoesNotContain("skipped-by-design", plan.AppendSummary(""));
    }

    [Theory]
    [InlineData("public class Parent { [Xunit.Fact] public void Inherited() {} }")]
    [InlineData("public class Parent : Root {} public class Root { [Xunit.Theory] public void Test() {} }")]
    [InlineData("public class Parent : Missing {}")]
    [InlineData("public class Parent : ProbeTests {}")]
    public void InheritedTestsOrUnknownAncestryKeepRemainder(string ancestors)
    {
        AssertUndemonstrated(Compare(ancestors: ancestors));
    }

    [Fact]
    public void ClassTraitWithTestFreeAncestorsDefers()
    {
        var plan = Compare(ancestors: "public abstract class Parent : Root {} public class Root : System.Object { public void Helper() {} }",
            classTrait: HostTrait, secondTrait: "");

        Assert.Empty(plan.Checks);
        Assert.Equal(Probe, Assert.Single(plan.Deferred!));
    }

    private static void AssertUndemonstrated(FocusedEvidenceNotRunPlan plan)
    {
        Assert.Empty(plan.Deferred!);
        Assert.Equal(Probe, Assert.Single(Assert.Single(plan.Checks).UndemonstratedSelections!));
    }

    private static FocusedEvidenceNotRunPlan Compare(string secondTrait = HostTrait, string? outcome = "NotExecuted",
        string ancestors = "", string classTrait = "", bool ambiguous = false, bool missingTrx = false,
        bool lockCheckoutSource = false)
    {
        using var worktree = new Worktree();
        worktree.Declare(InfrastructureTestsProject, "OrdinaryTests");
        var directory = Path.GetDirectoryName(Path.Combine(worktree.Root, InfrastructureTestsProject))!;
        if (ambiguous)
            File.WriteAllText(Path.Combine(directory, "Other.cs"),
                $$"""namespace Other; {{HostTrait}} public class ProbeTests { [Xunit.Fact] public void Test() {} }""");
        using var lockedSource = lockCheckoutSource
            ? File.Open(Path.Combine(worktree.Root, "Unrelated.cs"), FileMode.CreateNew, FileAccess.Write, FileShare.None)
            : null;
        var inheritance = ancestors.Length == 0 ? "" : ": Parent";
        File.WriteAllText(Path.Combine(directory, "ProbeTests.cs"), $$"""
            namespace Fixture;
            {{ancestors}}
            {{classTrait}}
            public class ProbeTests {{inheritance}}
            {
                [Xunit.Fact] {{HostTrait}} public void First() {}
                [Xunit.Fact] {{secondTrait}} public void Second() {}
            }
            """);
        var trx = Path.Combine(worktree.Root, "result.trx");
        var rows = outcome is null ? "" : $"""
            <UnitTestResult testId="b" testName="Fixture.ProbeTests.First" outcome="NotExecuted" />
            <UnitTestResult testId="c" testName="Fixture.ProbeTests.Second" outcome="{outcome}" />
            """;
        File.WriteAllText(trx, $"""
            <TestRun><Results>
                <UnitTestResult testId="a" testName="Fixture.OrdinaryTests.Runs" outcome="Passed" />
                {rows}
            </Results></TestRun>
            """);
        var check = new AcceptanceManifestCheck
        {
            Name = "selection", Type = "dotnet-test", Runner = "vstest", Project = InfrastructureTestsProject
        };
        var coverage = new FocusedEvidenceCoverage([new("Infrastructure.Tests:OrdinaryTests|ProbeTests", [check.Name])]);
        string[] paths = missingTrx ? [trx, Path.Combine(worktree.Root, "missing.trx")] : [trx];
        var result = new AcceptanceCheckResult(check.Name, true, 0, "", TestResultPaths: paths,
            ExecutedTestCount: outcome == "Passed" ? 2 : 1);
        return FocusedEvidenceNotRunPlan.Compare([check], [result], coverage, true, worktree.Root);
    }
}
