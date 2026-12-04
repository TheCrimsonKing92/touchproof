using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Fixture = PreTesterCoupledClassSelectionsTests.Fixture;

// Parallel-safe: each replay owns its candidate files and injects the relevant Git reads.
public sealed class PreTesterStructuralEditTriggerReplayTests
{
    private const string InfrastructureTests = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/";
    private const string AppOrchestration = "src/Mcg.AgentOrchestrator.App/Orchestration/";
    private const string CoreApplication = "src/Mcg.AgentOrchestrator.Core/Application/";
    private const string Persistence = "src/Mcg.AgentOrchestrator.Execution/Persistence/";
    private const string LedgerAdmission = AppOrchestration + "ConductorBatchLoop.ParallelAcceptanceAdmission.cs";
    private const string SchemaSeedStore = Persistence + "ProviderHoldSeedEvidenceStore.cs";
    private const string SchemaRepository = Persistence + "SqliteOrchestratorStateRepository.cs";
    private const string UnrelatedSource = "src/Mcg.AgentOrchestrator.App/Cli/ProviderUsageHoldReader.cs";
    private const string UnrelatedDocumentation = "docs/test-design-discipline.md";
    private const string UnrelatedMarkedClass = "UnrelatedStructuralTests";

    private static readonly AcceptanceGateEngineSettings ReplaySettings = AcceptanceGateEngineSettings.Parse($$"""
        { "checks": [
          { "name": "infra", "type": "dotnet-test", "project": "{{Fixture.Project}}" },
          { "name": "core", "type": "dotnet-test", "project": "tests/Mcg.AgentOrchestrator.Core.Tests/Mcg.AgentOrchestrator.Core.Tests.csproj" },
          { "name": "cli", "type": "dotnet-test", "project": "{{PreTesterCliSurfaceSelections.Project}}" }
        ] }
        """);

    private sealed record Attempt(string Id, string Candidate);
    private sealed record Change(char Status, string Path);
    private sealed record Candidate(string Guard, string Goal, Attempt[] Attempts,
        bool RecordedSetSelectedBeforeChange, bool EditOnlySelectedBeforeChange, Change[] Changes);

    // Each integration merge's second parent is its main-side base. The two probable guidance
    // candidates have identical diff paths and statuses and share the last row.
    private static readonly Candidate[] RecordedCandidates =
    [
        new("ConductorBatchLoopTestsStepLedger", "64429a31",
            [new("64429a31-0-20261130205955790-4118ca4b807d4fa79e71cb02ce8429d6", "867b97ebda7169270094f92bc13e24a90a1eae1a")],
            RecordedSetSelectedBeforeChange: true, EditOnlySelectedBeforeChange: true,
            [
                new('M', "docs/gate-admission-state-machines.md"),
                new('M', LedgerAdmission),
                new('M', AppOrchestration + "SoloBaselineRepairCoordinator.cs"),
                new('M', AppOrchestration + "SoloRepairFindingRecheckEligibility.cs"),
                new('A', AppOrchestration + "SoloRepairPassedPairReservation.cs"),
                new('M', InfrastructureTests + "ConductorBatchLoopTestsMergeTrainOldestWaiterPassBoundTests.cs"),
                new('M', InfrastructureTests + "SoloRepairFindingRecheckEligibilityTests.cs"),
                new('M', InfrastructureTests + "SoloRepairFindingRetirementTests.cs"),
            ]),
        new("StoreSchemaRegistryTests", "6cf7a2ac",
            [new("6cf7a2ac-0-20261130144249865-61b84aa3878f442eb3930753d5c35ed6", "83ad68237da5781a06de6e106874c5f483949e5d")],
            RecordedSetSelectedBeforeChange: true, EditOnlySelectedBeforeChange: false,
            [
                new('M', "src/Mcg.AgentOrchestrator.App/Cli/ProviderHoldSeedEvidenceRead.cs"),
                new('M', UnrelatedSource),
                new('A', Persistence + "ProviderHoldIndexPass.cs"),
                new('M', SchemaSeedStore),
                new('M', SchemaRepository),
                new('A', InfrastructureTests + "ProviderHoldIndexPassTests.cs"),
            ]),
        new("AcceptancePolicyShardPlannerLinkedSourceTests", "9b7ac026",
            [new("9b7ac026-0-20261201061209723-6337247dd868489a932e568619de3378", "aa8112387339c4586b6903bdb28cbee42122cff3")],
            RecordedSetSelectedBeforeChange: true, EditOnlySelectedBeforeChange: true,
            [
                new('A', InfrastructureTests + "FixtureGeneralGitScenario.cs"),
                new('A', InfrastructureTests + "FixtureIgnoreRules.cs"),
                new('A', InfrastructureTests + "FixtureStatusFormatter.cs"),
                new('A', InfrastructureTests + "FixtureUnifiedDiff.cs"),
                new('A', InfrastructureTests + "FixtureWorktreeScan.cs"),
                new('M', InfrastructureTests + "InProcessGitFunnel.cs"),
                new('M', InfrastructureTests + "InProcessGitFunnelCensusShapeFallbackTests.cs"),
                new('M', InfrastructureTests + "InProcessGitFunnelEquivalenceTests.cs"),
                new('A', InfrastructureTests + "InProcessGitFunnelGeneralFormsLaunchScopeTests.cs"),
                new('A', InfrastructureTests + "InProcessGitFunnelGeneralFormsParityTests.cs"),
                new('M', InfrastructureTests + "InfrastructureTestSupport.cs"),
                new('M', InfrastructureTests + "OwnerConsole/Mcg.AgentOrchestrator.Infrastructure.OwnerConsole.Tests.csproj"),
                new('M', InfrastructureTests + "StorageRetention/Mcg.AgentOrchestrator.Infrastructure.StorageRetention.Tests.csproj"),
            ]),
        new("EnvMutationLaneAuditGuardTestsForLaneA", "9b7ac026",
            [new("9b7ac026-0-20261201082617514-0a9a0c4dc6394d7f82bef7e4a523b864", "1390b0d6457fd3bfc7dafcc628375732cbfdb0bc")],
            RecordedSetSelectedBeforeChange: true, EditOnlySelectedBeforeChange: false,
            [
                new('A', InfrastructureTests + "FixtureGeneralGitScenario.cs"),
                new('M', InfrastructureTests + "FixtureRepositoryWriter.cs"),
                new('M', InfrastructureTests + "InProcessGitFunnel.cs"),
                new('M', InfrastructureTests + "InProcessGitFunnelCensusShapeFallbackTests.cs"),
                new('M', InfrastructureTests + "InProcessGitFunnelEquivalenceTests.cs"),
                new('A', InfrastructureTests + "InProcessGitFunnelGeneralFormsLaunchScopeTests.cs"),
                new('A', InfrastructureTests + "InProcessGitFunnelGeneralFormsParityTests.cs"),
                new('M', InfrastructureTests + "InfrastructureTestSupport.cs"),
            ]),
        new("GuidanceTextBudgetTests", "f0e7c2e4",
            [new("f0e7c2e4-0-20261201052647968-9be747380c6a48eabe2169c03e4a88ee", "7d64471b5cca3effeaadb33e86ebcd95db3aefb3"),
             new("f0e7c2e4-0-20261201055050443-41091e80adf54db286f7978f0c945b85", "658d8fb6987c7542a83bee1fa70e8d9747d3f120")],
            RecordedSetSelectedBeforeChange: true, EditOnlySelectedBeforeChange: true,
            [
                new('M', "AGENTS.md"),
                new('M', UnrelatedDocumentation),
                new('M', AppOrchestration + "AuthorBriefDraftChecks.cs"),
                new('A', AppOrchestration + "AuthorBriefDraftSwitchEnablingPathCheck.cs"),
                new('A', InfrastructureTests + "AuthorBriefDraftSwitchEnablingPathCheckTests.cs"),
                new('M', InfrastructureTests + "CliAuthorDraftBriefLintTests.cs"),
                new('M', InfrastructureTests + "CliAuthorDraftCommandTests.cs"),
                new('M', InfrastructureTests + "CliAuthorDraftCommandTestsHouseConventions.cs"),
                new('A', InfrastructureTests + "TestOnlyEnablementArchitectureTests.cs"),
                new('A', InfrastructureTests + "TestOnlyEnablementBaseline.txt"),
            ]),
    ];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void RecordedCandidateSelectsItsFailingGuard(int row)
    {
        var candidate = RecordedCandidates[row];
        Replay(candidate.Changes.Where(change => change.Status == 'M').ToArray(), candidate.EditOnlySelectedBeforeChange);
        Replay(candidate.Changes, candidate.RecordedSetSelectedBeforeChange);

        void Replay(Change[] changes, bool selectedBefore)
        {
            using var fixture = CreateFixture();
            foreach (var change in changes)
                fixture.Write(change.Path, FixtureContent(change.Path));

            var paths = changes.Select(change => change.Path).ToArray();
            var structuralPaths = ReadStructuralPaths(changes);
            var baseline = PreTesterLiveTreeStructuralSelections.Select(fixture.Root, paths, structuralPaths, _ => { });
            Assert.Equal(selectedBefore, baseline.Selections.Any(item => item.TestClass == candidate.Guard));

            var progress = new List<string>();
            var selection = Select(fixture, paths, structuralPaths, progress);
            var reason = $"{candidate.Goal} [{string.Join(", ", candidate.Attempts.Select(attempt => $"{attempt.Id} at {attempt.Candidate}"))}]";
            Assert.True(selection.Selections.Any(item => item.TestClass == candidate.Guard), reason);
            var kind = selectedBefore ? "live-tree-structural" : "live-tree-structural-edit";
            Assert.Contains(progress, line => line.StartsWith(
                $"PRE_TESTER_GUARD_SELECTED class={candidate.Guard} kind={kind} path=", StringComparison.Ordinal));
            if (selectedBefore)
                Assert.DoesNotContain(progress,
                    line => line.Contains(" kind=live-tree-structural-edit ", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("docs/diagram.png")]
    [InlineData(UnrelatedSource)]
    [InlineData(CoreApplication + "UnrelatedCoreSource.cs")]
    public void UnrelatedEditSelectsNoStructuralClass(string path)
    {
        using var fixture = CreateFixture();
        fixture.Write(path, FixtureContent(path));
        var progress = new List<string>();

        var selection = Select(fixture, [path], ReadStructuralPaths([new('M', path)]), progress);

        Assert.DoesNotContain(selection.Selections, item => MarkedClasses().Contains(item.TestClass));
        Assert.DoesNotContain(progress, line => line.Contains("kind=live-tree-structural", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(CoreApplication + "ReviewerBlockingFindingActorRule.cs")]
    [InlineData(CoreApplication + "NegativeControlRevertPolicy.cs")]
    [InlineData(CoreApplication + "GateTestSelectorForm.cs")]
    public void GuidanceHelperEditSelectsBudgetGuard(string path)
    {
        var progress = new List<string>();

        var selection = PreTesterGuardSelections.Create(new(), VerifiedRepositoryRoot.Find(), [path], "replay-base",
            progress.Add, ReplaySettings, structuralPathReader: (_, _) => ReadStructuralPaths([new('M', path)]),
            reverseDependencySelector: (_, _) => new(true, []),
            structuralEditDiffReader: (_, _, _) => new Dictionary<string, string>());

        Assert.Contains(selection.Selections, item => item.TestClass == "GuidanceTextBudgetTests");
        Assert.Contains($"PRE_TESTER_GUARD_SELECTED class=GuidanceTextBudgetTests kind=live-tree-structural-edit path={path}",
            progress);
    }

    [Fact]
    public void AddedTreePathStillSelectsEveryMarkedClass()
    {
        using var fixture = CreateFixture();
        const string path = InfrastructureTests + "AddedSource.cs";
        fixture.Write(path, "// added source");
        var progress = new List<string>();

        var selection = Select(fixture, [path], ReadStructuralPaths([new('A', path)]), progress);

        foreach (var name in MarkedClasses())
        {
            Assert.Contains(selection.Selections, item => item.TestClass == name);
            Assert.Contains($"PRE_TESTER_GUARD_SELECTED class={name} kind=live-tree-structural path={path}", progress);
        }
    }

    [Fact]
    public void RemovedSchemaStatementStillSelectsInventory()
    {
        using var fixture = CreateFixture();
        const string path = Persistence + "schema history.sql";
        fixture.Write(path, "-- schema removed");
        fixture.Write(UnrelatedSource, FixtureContent(UnrelatedSource));
        string[] paths = [path, UnrelatedSource];
        var progress = new List<string>();

        var selection = Select(fixture, paths, [], progress, edits => PreTesterStructuralEditTriggers.ParseRemovedText(
            $"""
            diff --git a/{path} b/{path}
            --- a/{path}
            +++ b/{path}
            @@ -1 +1 @@
            -CREATE TABLE IF NOT EXISTS Example (Id INTEGER);
            +-- schema removed
            diff --git a/{UnrelatedSource} b/{UnrelatedSource}
            --- a/{UnrelatedSource}
            +++ b/{UnrelatedSource}
            @@ -1 +1 @@
            -// previous source
            +// edited source
            """, edits));

        Assert.Contains(selection.Selections, item => item.TestClass == "StoreSchemaRegistryTests");
        Assert.Equal($"PRE_TESTER_GUARD_SELECTED class=StoreSchemaRegistryTests kind=live-tree-structural-edit path={path}",
            Assert.Single(progress.Where(line => line.Contains("kind=live-tree-structural-edit ", StringComparison.Ordinal))));
    }

    private static PreTesterGuardSelections Select(Fixture fixture, string[] paths, IReadOnlyList<string> structuralPaths,
        List<string> progress, Func<IReadOnlyList<string>, IReadOnlyDictionary<string, string>>? removed = null) =>
        PreTesterGuardSelections.Create(new(), fixture.Root, paths, "replay-base", progress.Add, ReplaySettings,
            structuralPathReader: (_, _) => structuralPaths, reverseDependencySelector: (_, _) => new(true, []),
            structuralEditDiffReader: (_, _, edits) => removed?.Invoke(edits) ?? new Dictionary<string, string>());

    private static IReadOnlyList<string> ReadStructuralPaths(IEnumerable<Change> changes) =>
        PreTesterCoupledClassSelections.ParseStructuralPaths(
            string.Concat(changes.Select(change => $"{change.Status}\0{change.Path}\0")));

    private static Fixture CreateFixture()
    {
        var fixture = new Fixture();
        foreach (var name in MarkedClasses().Where(name => name != "GuidanceTextBudgetTests"))
            fixture.Test(name, prefix: "[LiveTreeStructural]");
        fixture.Write("tests/Mcg.AgentOrchestrator.Core.Tests/GuidanceTextBudgetTests.cs",
            """
            [LiveTreeStructural]
            public class GuidanceTextBudgetTests
            {
                [Fact] public void Works() { ReadRepositoryFile("AGENTS.md"); }
                private static string ReadRepositoryFile(string path) => path;
            }
            """);
        fixture.Write(PreTesterCliSurfaceSelections.Project, "<Project />");
        fixture.Write(Path.Combine(Path.GetDirectoryName(PreTesterCliSurfaceSelections.Project)!, "CliReplayInventoryTests.cs"),
            "public class CliReplayInventoryTests { [Fact] public void Works() {} }");
        return fixture;
    }

    private static IEnumerable<string> MarkedClasses() =>
        RecordedCandidates.Select(candidate => candidate.Guard).Append(UnrelatedMarkedClass);

    private static string FixtureContent(string path) => path switch
    {
        LedgerAdmission => "ConductorTickStepLedger.Measure(\"prep-passed-pair-reservation\", () => { });",
        SchemaSeedStore or SchemaRepository => "// CREATE TABLE IF NOT EXISTS Example (Id INTEGER);",
        "AGENTS.md" => "# Guidance",
        _ when path.EndsWith(".csproj", StringComparison.Ordinal) => "<Project />",
        _ => "// edited source"
    };
}
