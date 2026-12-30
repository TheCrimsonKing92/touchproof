using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each test owns its temporary tree, and structural git reads are injected.
public sealed class PreTesterLaunchBudgetGuardClassesTests : IDisposable
{
    private const string ProjectName = "Mcg.AgentOrchestrator.Infrastructure.Tests";
    private const string BudgetClass = nameof(MultiRepositoryLandingRepairLaunchBudgetTests);
    private const string AppSource = "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs";
    private const string RepairSource = "src/Mcg.AgentOrchestrator.App/Orchestration/MultiRepositoryLandingRepair.cs";
    private const string SweepClass = nameof(CliCommandTestsTerminalSweepColdFacts);
    private const string MergeClass = nameof(MergeTrainWorkspaceGitLaunchBudgetTests);
    private const string EnsureClass = nameof(GoalWorktreeEnsureLaunchBudgetTests);
    private static readonly FindingEvidenceSelection BudgetSelection = new(ProjectName, BudgetClass);
    private static readonly string[] MandatoryClasses =
    [
        BudgetClass,
        nameof(HeavyFixtureGitLaunchReductionTests),
        nameof(MergeTrainWorkspaceGitLaunchBudgetTests),
        nameof(GoalWorktreeEnsureLaunchBudgetTests)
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
    [InlineData(RepairSource, false, BudgetClass)]
    [InlineData(RepairSource, true, BudgetClass)]
    [InlineData("src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/HeavyFixtureGitLaunchBoundCheck.cs", false,
        nameof(HeavyFixtureGitLaunchReductionTests))]
    [InlineData("src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.MergeTrains.cs", false, MergeClass)]
    [InlineData("src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.Create.cs", false, EnsureClass)]
    [InlineData("src/Mcg.AgentOrchestrator.App/Orchestration/TerminalGoalSweep.cs", false, SweepClass)]
    [InlineData("src/Mcg.AgentOrchestrator.App/Orchestration/TERMINALGOALSWEEP.cs", false, SweepClass)]
    [InlineData("src/Mcg.AgentOrchestrator.Execution/Processes/GitCli.cs", false,
        BudgetClass, MergeClass, EnsureClass, SweepClass)]
    [InlineData("src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.GitOps.cs", false,
        MergeClass, EnsureClass, SweepClass)]
    public void ShippingSourceChangeSelectsMatchingClasses(string path, bool includesDocumentation, params string[] expected)
    {
        string[] paths = ["src/Mcg.AgentOrchestrator.Infrastructure/Other.cs", path];
        var guards = Select(includesDocumentation ? ["README.md", .. paths] : paths);

        AssertRegisteredLaunchBudgetSelections(guards, path, expected);
    }

    [Fact]
    public void UnlistedShippingSourceChangeSelectsNoLaunchBudgetClass()
    {
        Assert.DoesNotContain(GuardClassCallPaths.LaunchBudget.Values,
            paths => paths.Contains(AppSource, StringComparer.OrdinalIgnoreCase));
        var guards = Select([AppSource]);
        Assert.DoesNotContain(guards.Selections, selection =>
            PreTesterLaunchBudgetGuardClasses.ContainsClass(selection.TestClass));
        Assert.Empty(LaunchBudgetLines());
        var result = PreTesterLaunchBudgetGuardClasses.Select(_root, [AppSource]);
        Assert.Empty(result.Selections);
        Assert.Null(result.TriggerPath);
    }

    [Theory]
    [InlineData(RepairSource, true)]
    [InlineData(AppSource, false)]
    public void ResumeKeepsLaunchBudgetClassWhenPriorAttemptOmittedIt(string source, bool matches)
    {
        // Also select the class as a changed-file guard, whose resume filter would otherwise drop it.
        File.WriteAllText(Path.Combine(_root, TestSource(BudgetClass)), $$"""
            public class {{BudgetClass}}
            {
                [Fact] public void ReadsSource() => File.ReadAllText("{{source}}");
            }
            """);
        string[] prior = [$"{ProjectName}:OtherTests"];
        var guards = Select([source], prior);

        Assert.Contains($"PRE_TESTER_GUARD_SELECTED class={BudgetClass} kind=read path={source}", _lines);
        var retained = guards.RetainStartedSelections(guards.Selections, prior,
            ConductorDriver.FormatFindingEvidenceSelection);
        if (matches)
        {
            AssertRegisteredLaunchBudgetSelections(guards, source, BudgetClass);
            Assert.Contains(BudgetSelection, retained);
        }
        else
        {
            Assert.Empty(LaunchBudgetLines());
            Assert.DoesNotContain(BudgetSelection, retained);
        }
    }

    [Fact]
    public void ResumedUnlistedShippingChangeKeepsRecordedReverseDependencyBlock()
    {
        var recorded = new FindingEvidenceSelection("Infrastructure.Tests", "RecordedDependencyTests");
        var prior = new PreTesterEvidenceEntry("started", "sha", "receipt",
            [ConductorDriver.FormatFindingEvidenceSelection(recorded)], [], null, []);
        var guards = Select([AppSource], prior.Selections);
        var resumed = guards.Augment(new([], []), new AcceptanceGateEngineSettings(), prior,
            ConductorDriver.FormatFindingEvidenceSelection);

        Assert.Contains(recorded, resumed.Selections);
        Assert.DoesNotContain(resumed.Selections, selection =>
            PreTesterLaunchBudgetGuardClasses.ContainsClass(selection.TestClass));
    }

    [Fact]
    public void Goal52a3a67cChangedPathsSelectLandingRepairAndTerminalSweep()
    {
        var guards = Select([
            AppSource,
            "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorTickStepLedger.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/CandidateManifestIdentityMemo.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.CandidateIdentity.cs"
        ]);

        AssertRegisteredLaunchBudgetSelections(guards,
            "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorTickStepLedger.cs", BudgetClass, SweepClass);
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

    private void AssertRegisteredLaunchBudgetSelections(PreTesterGuardSelections guards, string trigger,
        params string[] expected)
    {
        var names = PreTesterLaunchBudgetGuardClasses.Entries.Select(entry => entry.TestClass).ToArray();
        Assert.All(MandatoryClasses, name => Assert.Contains(name, names));
        Assert.Equal(expected.Order(StringComparer.Ordinal).Select(name => new FindingEvidenceSelection(ProjectName, name)),
            guards.Selections.Where(selection => PreTesterLaunchBudgetGuardClasses.ContainsClass(selection.TestClass))
                .OrderBy(selection => selection.TestClass, StringComparer.Ordinal));
        Assert.Equal(expected.Select(name => $"PRE_TESTER_GUARD_SELECTED class={name} kind=launch-budget path={trigger}")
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
