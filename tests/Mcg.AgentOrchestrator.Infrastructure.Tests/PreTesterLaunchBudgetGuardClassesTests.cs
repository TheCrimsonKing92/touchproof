using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each test owns its temporary tree, and structural git reads are injected.
public sealed class PreTesterLaunchBudgetGuardClassesTests : IDisposable
{
    private const string ProjectName = "Mcg.AgentOrchestrator.Infrastructure.Tests";
    private const string BudgetClass = "MultiRepositoryLandingRepairLaunchBudgetTests";
    private const string BudgetSource = $"tests/{ProjectName}/{BudgetClass}.cs";
    private const string AppSource = "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs";
    private static readonly FindingEvidenceSelection BudgetSelection = new(ProjectName, BudgetClass);
    private readonly string _root = ConductorDriverTests.CreateTempDirectory();
    private readonly List<string> _lines = [];

    public PreTesterLaunchBudgetGuardClassesTests()
    {
        var project = Path.Combine(_root, "tests", ProjectName);
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, ProjectName + ".csproj"), "<Project />");
        File.WriteAllText(Path.Combine(_root, BudgetSource), $"public class {BudgetClass} {{ }}");
    }

    [Fact]
    public void ShippingSourceChangeSelectsLaunchBudgetClassAndLogsFirstPath()
    {
        var guards = Select(["README.md", "src/Mcg.AgentOrchestrator.Infrastructure/Other.cs", AppSource]);

        Assert.Contains(BudgetSelection, guards.Selections);
        Assert.Equal($"PRE_TESTER_GUARD_SELECTED class={BudgetClass} kind=launch-budget path={AppSource}",
            Assert.Single(LaunchBudgetLines()));
    }

    [Fact]
    public void ResumeKeepsLaunchBudgetClassWhenPriorAttemptOmittedIt()
    {
        // Also select the class as a changed-file guard, whose resume filter would otherwise drop it.
        File.WriteAllText(Path.Combine(_root, BudgetSource), $$"""
            public class {{BudgetClass}}
            {
                [Fact] public void ReadsSource() => File.ReadAllText("{{AppSource}}");
            }
            """);
        string[] prior = [$"{ProjectName}:OtherTests"];
        var guards = Select([AppSource], prior);

        Assert.Contains($"PRE_TESTER_GUARD_SELECTED class={BudgetClass} kind=read path={AppSource}", _lines);
        Assert.Single(LaunchBudgetLines());
        var retained = guards.RetainStartedSelections(guards.Selections, prior,
            ConductorDriver.FormatFindingEvidenceSelection);
        Assert.Contains(BudgetSelection, retained);
    }

    [Fact]
    public void Goal52a3a67cChangedPathsSelectLaunchBudgetClass()
    {
        var guards = Select([
            AppSource,
            "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorTickStepLedger.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/CandidateManifestIdentityMemo.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.CandidateIdentity.cs"
        ]);

        Assert.Contains(BudgetSelection, guards.Selections);
        Assert.Single(LaunchBudgetLines());
    }

    [Fact]
    public void DocumentationOnlyChangesDoNotSelectLaunchBudgetClass()
    {
        var guards = Select(["README.md", "docs/guide.md"]);

        Assert.DoesNotContain(BudgetSelection, guards.Selections);
        Assert.Empty(LaunchBudgetLines());
    }

    [Fact]
    public void TestsOnlyChangesDoNotSelectLaunchBudgetClass()
    {
        var guards = Select([BudgetSource]);

        Assert.DoesNotContain(BudgetSelection, guards.Selections);
        Assert.Empty(LaunchBudgetLines());
    }

    private PreTesterGuardSelections Select(IReadOnlyList<string> paths, IReadOnlyList<string>? prior = null) =>
        PreTesterGuardSelections.Create(new(), _root, paths, "replay-base", _lines.Add,
            priorSelections: prior, structuralPathReader: (_, _) => [],
            structuralEditDiffReader: (_, _, _) => new Dictionary<string, string>());

    private IEnumerable<string> LaunchBudgetLines() =>
        _lines.Where(line => line.Contains(" kind=launch-budget ", StringComparison.Ordinal));

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
