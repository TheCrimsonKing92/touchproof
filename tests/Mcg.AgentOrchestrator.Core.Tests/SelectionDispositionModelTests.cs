using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Core.SelectionDisposition;
using static Mcg.AgentOrchestrator.Core.SelectionDispositionReducer;

// Parallel-safe: each fixture owns its data and the document is read-only.
[LiveTreeStructural]
public sealed class SelectionDispositionModelTests
{
    private const string Red = "Ns.Mixed.RealRed";
    private const string SkippedClass = "Ns.AlwaysSkippedTests";

    private static SelectionDispositionEvidence GreenWithSkip()
    {
        var green = Enumerable.Range(1, 263).Select(i => $"Ns.GreenTests.Case{i:D3}").ToArray();
        string[] members = [.. green, SkippedClass];
        return new("Ns", members, members, green, [], [SkippedClass])
        {
            IsAllSkipped = true,
            ResultFilesPresent = true
        };
    }

    private static SelectionDispositionEvidence RedWithSkips(string[] executed)
    {
        string[] members = [Red, "Ns.Mixed.SkipA", "Ns.Mixed.SkipB"];
        return new("Ns.Mixed", members, members, executed, [Red], members[1..])
        {
            ResultFilesPresent = true
        };
    }

    private static IEnumerable<(SelectionDispositionEvidence Evidence, SelectionDisposition Expected)> Cases()
    {
        var pass = new SelectionDispositionEvidence("A", ["A"], ["A"], ["A"], [], [])
        {
            ResultFilesPresent = true
        };
        var skip = new SelectionDispositionEvidence("A", ["A"], ["A"], [], [], ["A"]);
        var compile = new SelectionDispositionEvidence("Build", [], [], [], [], [])
        {
            HasCompilerOrBuildDiagnostic = true
        };
        yield return (pass, ExecutedPass);
        yield return (GreenWithSkip(), ProvenStaticSkip);
        yield return (RedWithSkips([Red]), ExecutedFailure);
        yield return (new("Partial", ["A", "B", "C"], ["A", "B", "C"], ["A"], [], [])
            { ResultFilesPresent = true }, AmbiguousOrMissingResults);
        yield return (new("HelperWithoutTests", [], [], [], [], []) { ResultFilesPresent = true }, ZeroMatch);
        yield return (compile, CompilerDiagnostic);
        yield return (new("Filter", ["X"], [], [], [], []), ZeroMatch);
        yield return (pass with { HasInfrastructureFailure = true }, InfrastructureFailure);
        yield return (compile with { HasInfrastructureFailure = true }, CompilerDiagnostic);
        yield return (RedWithSkips([Red]) with { HasInfrastructureFailure = true }, InfrastructureFailure);
        yield return (RedWithSkips([Red]) with { ResultFilesPresent = false }, ExecutedFailure);
        yield return (pass with { ResultFilesPresent = false }, AmbiguousOrMissingResults);
        yield return (new("Gate", ["A"], ["A"], [], [], []) { IsGateOnlyExecution = true },
            AmbiguousOrMissingResults);
        yield return (skip with { IsAllSkipped = true, IsGateOnlyExecution = true }, GateOnlyExecution);
        yield return (skip with { IsAllSkipped = true }, ProvenStaticSkip);
        yield return (skip, AmbiguousOrMissingResults);
        yield return (new("Unknown", [], ["A"], [], [], []), AmbiguousOrMissingResults);
        yield return (new("Case", ["Ns.A"], ["Ns.A"], ["ns.a"], [], [])
            { ResultFilesPresent = true }, AmbiguousOrMissingResults);
    }

    [Fact]
    public void Fixtures_ExactResults_ReachEveryDisposition()
    {
        var reached = new HashSet<SelectionDisposition>();
        foreach (var (evidence, expected) in Cases())
        {
            var actual = Reduce(evidence);
            Assert.Equal(expected, actual);
            Assert.Equal(actual, Reduce(evidence));
            reached.Add(actual);
        }

        var members = Enum.GetValues<SelectionDisposition>();
        Assert.Equal(8, members.Length);
        Assert.All(members, member => Assert.Contains(member, reached));
    }

    [Fact]
    public void GreenWithUnexecutedClass_RequiresProvenSkip()
    {
        var evidence = GreenWithSkip();
        Assert.Equal(263, evidence.ExecutedIdentities!.Count);
        Assert.Empty(evidence.FailingIdentities!);
        Assert.DoesNotContain(SkippedClass, evidence.ExecutedIdentities!);
        Assert.Equal(SkippedClass, Assert.Single(evidence.SkippedIdentities!));
        var actual = Reduce(evidence);
        Assert.Equal(ProvenStaticSkip, actual);
        Assert.NotEqual(ExecutedFailure, actual);
        Assert.NotEqual(CompilerDiagnostic, actual);
        Assert.Equal(ProvenStaticSkip, Reduce(evidence with { HasCompilerOrBuildDiagnostic = true }));
    }

    [Fact]
    public void RedAmongSkips_RequiresExecutionOfTheNamedFailure()
    {
        var evidence = RedWithSkips([Red]);
        Assert.Equal(Red, Assert.Single(evidence.FailingIdentities!));
        Assert.Contains(Red, evidence.ExecutedIdentities!);
        Assert.Equal(ExecutedFailure, Reduce(evidence));
        Assert.Equal(AmbiguousOrMissingResults, Reduce(RedWithSkips([])));
    }

    [Fact]
    public void NoFailuresWithSkippedOrUnexecutedMembers_ExcludeRedAndCompiler()
    {
        var protectedCases = Cases().Select(row => row.Evidence)
            .Where(item => item.FailingIdentities!.IsEmpty && (!item.SkippedIdentities!.IsEmpty
                || item.DiscoveredIdentities!.Except(item.ExecutedIdentities!).Any()))
            .ToArray();
        Assert.NotEmpty(protectedCases);
        foreach (var item in protectedCases)
        {
            foreach (var evidence in new[] { item, item with { HasCompilerOrBuildDiagnostic = true } })
            {
                var actual = Reduce(evidence);
                Assert.NotEqual(ExecutedFailure, actual);
                Assert.NotEqual(CompilerDiagnostic, actual);
            }
        }
    }

    [Fact]
    public void MalformedEvidence_IsAmbiguous()
    {
        Assert.Equal(AmbiguousOrMissingResults, Reduce(null));
        Assert.Equal(AmbiguousOrMissingResults, Reduce(new(" ", [], [], [], [], [])));
        Assert.Equal(AmbiguousOrMissingResults, Reduce(new("A", null, [], [], [], [])));
        Assert.Equal(AmbiguousOrMissingResults, Reduce(new("A", [], [" "], [], [], [])));
    }

    [Fact]
    public void DuplicateAndMutableInputs_PreserveOriginalObligations()
    {
        var executed = new List<string> { "A", "A" };
        var evidence = new SelectionDispositionEvidence("A", ["A"], ["A", "Other"], executed, [], [])
        {
            ResultFilesPresent = true
        };
        executed.Clear();
        Assert.Equal("A", Assert.Single(evidence.ExecutedIdentities!));
        Assert.Equal(ExecutedPass, Reduce(evidence));
    }

    [Fact]
    public void Document_M9ListsEveryDispositionAsTerminal()
    {
        var path = Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md");
        var section = File.ReadLines(path)
            .SkipWhile(line => !line.StartsWith("## M9.", StringComparison.Ordinal))
            .Skip(1)
            .TakeWhile(line => !line.StartsWith("## ", StringComparison.Ordinal))
            .ToArray();
        Assert.Contains(section, line => line.Contains(
            "src/Mcg.AgentOrchestrator.Core/Application/SelectionDispositionReducer.cs", StringComparison.Ordinal));
        var rows = section.Where(line => line.StartsWith("| ", StringComparison.Ordinal))
            .Skip(2).Select(line => line.Split('|', StringSplitOptions.TrimEntries)).ToArray();
        Assert.Equal(Enumerable.Range(0, 10).Select(index => index.ToString()), rows.Select(row => row[1]));
        Assert.All(rows, row => Assert.Equal("Terminal", row[6]));
        foreach (var member in Enum.GetNames<SelectionDisposition>())
        {
            Assert.Contains(rows, row => row[4] == member);
        }
    }
}
