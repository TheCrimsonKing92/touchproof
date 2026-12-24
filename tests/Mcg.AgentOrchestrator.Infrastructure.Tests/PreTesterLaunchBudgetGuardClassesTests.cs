using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each test owns its temporary tree, and structural git reads are injected.
public sealed class PreTesterLaunchBudgetGuardClassesTests : IDisposable
{
    private const string ProjectName = "Mcg.AgentOrchestrator.Infrastructure.Tests";
    private const string BudgetClass = nameof(MultiRepositoryLandingRepairLaunchBudgetTests);
    private const string AppSource = "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs";
    private static readonly FindingEvidenceSelection BudgetSelection = new(ProjectName, BudgetClass);
    private static readonly string[] MandatoryClasses =
    [
        BudgetClass,
        nameof(HeavyFixtureGitLaunchReductionTests),
        nameof(MergeTrainWorkspaceGitLaunchBudgetTests),
        nameof(GoalWorktreeEnsureLaunchBudgetTests),
        nameof(CliCommandTestsTerminalSweepCommands)
    ];
    private readonly string _root = ConductorDriverTests.CreateTempDirectory();
    private readonly List<string> _lines = [];

    public PreTesterLaunchBudgetGuardClassesTests()
    {
        var project = Path.Combine(_root, "tests", ProjectName);
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, ProjectName + ".csproj"), "<Project />");
        foreach (var entry in PreTesterLaunchBudgetGuardClasses.Entries)
            File.WriteAllText(Path.Combine(_root, TestSource(entry.TestClass)), $"public class {entry.TestClass} {{ }}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShippingSourceChangeSelectsEveryLaunchBudgetClassAndLogsFirstPath(bool includesDocumentation)
    {
        string[] paths = ["src/Mcg.AgentOrchestrator.Infrastructure/Other.cs", AppSource];
        var guards = Select(includesDocumentation ? ["README.md", .. paths] : paths);

        AssertRegisteredLaunchBudgetSelections(guards);
    }

    [Fact]
    public void ResumeKeepsLaunchBudgetClassWhenPriorAttemptOmittedIt()
    {
        // Also select the class as a changed-file guard, whose resume filter would otherwise drop it.
        File.WriteAllText(Path.Combine(_root, TestSource(BudgetClass)), $$"""
            public class {{BudgetClass}}
            {
                [Fact] public void ReadsSource() => File.ReadAllText("{{AppSource}}");
            }
            """);
        string[] prior = [$"{ProjectName}:OtherTests"];
        var guards = Select([AppSource], prior);

        Assert.Contains($"PRE_TESTER_GUARD_SELECTED class={BudgetClass} kind=read path={AppSource}", _lines);
        AssertRegisteredLaunchBudgetSelections(guards);
        var retained = guards.RetainStartedSelections(guards.Selections, prior,
            ConductorDriver.FormatFindingEvidenceSelection);
        Assert.Contains(BudgetSelection, retained);
    }

    [Fact]
    public void Goal52a3a67cChangedPathsSelectEveryRegisteredLaunchBudgetClass()
    {
        var guards = Select([
            AppSource,
            "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorTickStepLedger.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/CandidateManifestIdentityMemo.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.CandidateIdentity.cs"
        ]);

        AssertRegisteredLaunchBudgetSelections(guards);
    }

    [Fact]
    public void DocumentationOnlyChangesDoNotSelectLaunchBudgetClasses()
    {
        var guards = Select(["README.md", "docs/guide.md"]);

        Assert.DoesNotContain(guards.Selections, selection =>
            PreTesterLaunchBudgetGuardClasses.ContainsClass(selection.TestClass));
        Assert.Empty(LaunchBudgetLines());
    }

    [Fact]
    public void TestsOnlyChangesDoNotSelectLaunchBudgetClasses()
    {
        var guards = Select(MandatoryClasses.Select(TestSource).ToArray());

        Assert.DoesNotContain(guards.Selections, selection =>
            PreTesterLaunchBudgetGuardClasses.ContainsClass(selection.TestClass));
        Assert.Empty(LaunchBudgetLines());
    }

    private static string TestSource(string name) => $"tests/{ProjectName}/{name}.cs";

    private void AssertRegisteredLaunchBudgetSelections(PreTesterGuardSelections guards)
    {
        var names = PreTesterLaunchBudgetGuardClasses.Entries.Select(entry => entry.TestClass).ToArray();
        Assert.All(MandatoryClasses, name => Assert.Contains(name, names));
        Assert.All(names, name => Assert.Contains(new FindingEvidenceSelection(ProjectName, name), guards.Selections));
        Assert.Equal(names.Select(name => $"PRE_TESTER_GUARD_SELECTED class={name} kind=launch-budget path={AppSource}")
                .Order(StringComparer.Ordinal), LaunchBudgetLines().Order(StringComparer.Ordinal));
    }

    private PreTesterGuardSelections Select(IReadOnlyList<string> paths, IReadOnlyList<string>? prior = null) =>
        PreTesterGuardSelections.Create(new(), _root, paths, "replay-base", _lines.Add,
            priorSelections: prior, structuralPathReader: (_, _) => [],
            structuralEditDiffReader: (_, _, _) => new Dictionary<string, string>());

    private IEnumerable<string> LaunchBudgetLines() =>
        _lines.Where(line => line.Contains(" kind=launch-budget ", StringComparison.Ordinal));

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
