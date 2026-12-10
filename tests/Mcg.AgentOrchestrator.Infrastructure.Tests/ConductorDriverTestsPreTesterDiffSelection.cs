using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverTestsPreTesterDeferredEvidenceExitNotes;
using static PreTesterDiffTestClassesTests;

[Xunit.Collection("IsolatedProcessSpawning")]
public sealed class ConductorDriverTestsPreTesterDiffSelection
{
    private const string Project = "Mcg.AgentOrchestrator.Infrastructure.Tests";
    private const string Umbrella = AcceptancePolicyShardPlanner.InfrastructureTestsProject;
    private const string Cli = $"tests/{Project}/Cli/Mcg.AgentOrchestrator.Infrastructure.Cli.Tests.csproj";
    private const string Acceptance = $"tests/{Project}/Acceptance/Mcg.AgentOrchestrator.Infrastructure.Acceptance.Tests.csproj";
    private const string Added = "Infrastructure.Tests:AddedAlphaTests";
    private const string Changed = "Infrastructure.Tests:ChangedBetaTests";
    private const string Declared = "Infrastructure.Tests:DeferredGammaTests";
    private const string SelectedPrefix = "pre-tester-deferred-evidence selected: ";

    [Fact]
    public void MissingTestsFieldRunsBothDiffClassesBeforeTester() =>
        AssertSelection(null, [Added, Changed], "<none>");

    [Theory]
    [InlineData("deferred - DeferredGammaTests", Declared)]
    [InlineData("pass - DeferredGammaTests, ChangedBetaTests", Declared + "," + Changed)]
    [InlineData("deferred - DeferredGammaTests, malformed prose, `ChangedBetaTests`", Declared + "," + Changed)]
    public void DeclarationAddsToDiffWithoutDuplicatingExecution(string testsField, string provenance) =>
        AssertSelection(testsField, [Added, Changed, Declared], provenance);

    [Theory]
    [InlineData(null, "<none>")]
    [InlineData("", "<none>")]
    [InlineData("deferred - MissingClass", "MissingClass")]
    [InlineData("pass - ran", "<none>")]
    public void DiffWithoutTestClassesAndNoUsableDeclarationDeclines(string? testsField, string parsed)
    {
        using var scenario = new Scenario(testsField, Project, "FixtureHelper");
        var helper = Path.Combine(scenario.Worktree, "tests", Project, "FixtureHelper.cs");
        File.WriteAllText(helper, "public class FixtureHelper { public void Help() {} }");

        scenario.AssertSkipped($"exit=no-test-class-changed prior=<none> parsed={parsed} not_run={parsed}" +
            Scenario.EmptySelectionReason, (worktree, _, _) => PreTesterDiffTestClasses.Select(
                ["src/Foo.cs", $"tests/{Project}/FixtureHelper.cs"],
                [$"tests/{Project}/{Project}.csproj", $"tests/{Project}/FixtureHelper.cs"],
                path => File.ReadAllText(Path.Combine(worktree, path))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResumedRequestUsesRecordedOriginsWhenSelectionDrifts(bool hasRecordedOrigins)
    {
        using var scenario = new Scenario("pass - AddedAlphaTests", prepareCandidate: PrepareCandidate);
        var identity = ConductorDriver.BuildFindingEvidenceIdentity(new FindingEvidenceRequest(
            [new("Infrastructure.Tests", "AddedAlphaTests"), new("Infrastructure.Tests", "DeferredGammaTests")]));
        var receiptId = ConductorDriver.CreateFindingEvidenceReceiptId(scenario.Candidate, "pre-tester-deferred", identity);
        var started = new PreTesterEvidenceEntry("started", scenario.Candidate, receiptId,
            [Added, Declared], [], null, [],
            DiffSelections: hasRecordedOrigins ? [Added] : null,
            DeclaredSelections: hasRecordedOrigins ? [Declared] : null);
        scenario.Kernel.RecordFindingEvidenceRequest(scenario.Goal.Id, scenario.Tester.Id,
            PreTesterEvidenceIndexLines.FormatMarker(started));
        var requests = new List<string>();
        var roles = new List<AgentRole>();
        var driver = scenario.Driver(request =>
        {
            requests.Add(request);
            return ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(
                scenario.Root, request, scenario.Candidate);
        }, roles.Add);
        driver.PreTesterDiffSelection = (worktree, baseline, candidate) =>
            PreTesterDiffTestClasses.Read(worktree, baseline, candidate);

        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        Assert.Equal([Added, Declared], Assert.Single(requests).Split(';', StringSplitOptions.TrimEntries));
        Assert.Equal([AgentRole.Tester], roles);
        var receipt = Assert.IsType<PreTesterEvidenceEntry>(
            PreTesterEvidenceIndexLines.Latest(scenario.Goal, scenario.Tester.Id, scenario.Candidate));
        Assert.Equal("green", receipt.Outcome);
        Assert.Equal(receiptId, receipt.ReceiptId);
        Assert.Equal(started.DiffSelections, receipt.DiffSelections);
        Assert.Equal(started.DeclaredSelections, receipt.DeclaredSelections);
        var note = Assert.Single(scenario.Goal.Timeline, evt => evt.TaskId == scenario.Developer.Id &&
            evt.Kind == ProgressKind.TaskNote && evt.Message.StartsWith(SelectedPrefix, StringComparison.Ordinal));
        var diff = hasRecordedOrigins ? Added : "<unknown>";
        var declared = hasRecordedOrigins ? Declared : "<unknown>";
        Assert.Equal($"{SelectedPrefix}diff={diff} declared={declared} receipt={receipt.ReceiptId}", note.Message);
    }

    [Fact]
    public void AmbiguousDeclarationDoesNotRejectDiffOrResolvableDeclaration()
    {
        using var scenario = new Scenario("deferred - AmbiguousTests, DeferredGammaTests",
            prepareCandidate: worktree => PrepareCandidate(worktree, () =>
            {
                WriteExtractedTest(worktree, Cli, "AmbiguousTests");
                WriteExtractedTest(worktree, Acceptance, "AmbiguousTests");
            }));
        var settings = new AcceptanceGateEngineSettings
        {
            MtpInvocations = [new() { Project = Cli }, new() { Project = Acceptance }]
        };

        var entry = RunThroughFocusedPlanner(scenario, settings);

        Assert.Equal([$"{Umbrella}:AddedAlphaTests", $"{Umbrella}:ChangedBetaTests"], entry.DiffSelections);
        Assert.Equal([$"{Umbrella}:DeferredGammaTests"], entry.DeclaredSelections);
        Assert.Equal(["AmbiguousTests"], entry.NotRun);
    }

    [Fact]
    public void DiffOwnedUmbrellaClassRunsInRootProjectDespiteExtractedNamesake()
    {
        using var scenario = new Scenario(null, prepareCandidate: worktree => PrepareCandidate(worktree,
            () => WriteExtractedTest(worktree, Cli, "ChangedBetaTests")));
        var settings = new AcceptanceGateEngineSettings { MtpInvocations = [new() { Project = Cli }] };

        var entry = RunThroughFocusedPlanner(scenario, settings);

        Assert.Equal([$"{Umbrella}:AddedAlphaTests", $"{Umbrella}:ChangedBetaTests"], entry.DiffSelections);
        Assert.Empty(entry.DeclaredSelections!);
    }

    private static PreTesterEvidenceEntry RunThroughFocusedPlanner(Scenario scenario, AcceptanceGateEngineSettings settings)
    {
        var order = new List<string>();
        var driver = scenario.Driver(request =>
        {
            Assert.True(GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(request, settings, scenario.Worktree,
                out var checks, out var coverage, out var rejection), rejection.Detail);
            Assert.NotEmpty(checks);
            Assert.All(checks, check => Assert.Equal(Umbrella, check.Project));
            Assert.Empty(coverage.DroppedSelections ?? []);
            order.Add("focused");
            return ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(
                scenario.Root, request, scenario.Candidate);
        }, role => order.Add(role.ToString()), settings);
        driver.PreTesterDiffSelection = (worktree, baseline, candidate) =>
            PreTesterDiffTestClasses.Read(worktree, baseline, candidate, settings);

        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        Assert.Equal(["focused", "Tester"], order);
        var entry = Assert.IsType<PreTesterEvidenceEntry>(
            PreTesterEvidenceIndexLines.Latest(scenario.Goal, scenario.Tester.Id, scenario.Candidate));
        Assert.Equal("green", entry.Outcome);
        return entry;
    }

    private static void AssertSelection(string? testsField, string[] expected, string declaredProvenance)
    {
        using var scenario = new Scenario(testsField, prepareCandidate: PrepareCandidate);
        var requests = new List<string>();
        var order = new List<string>();
        var driver = scenario.Driver(request =>
        {
            requests.Add(request);
            order.Add("focused");
            return ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(
                scenario.Root, request, scenario.Candidate);
        }, role => order.Add(role.ToString()));
        driver.PreTesterDiffSelection = (worktree, baseline, candidate) =>
        {
            Assert.Equal(scenario.Baseline, baseline);
            Assert.Equal(scenario.Candidate, candidate);
            return PreTesterDiffTestClasses.Read(worktree, baseline, candidate);
        };

        driver.AdvanceOnce(scenario.Goal, ConductorAutonomyPolicy.Conservative);

        Assert.Equal(["focused", "Tester"], order);
        Assert.Equal(expected, Assert.Single(requests).Split(';', StringSplitOptions.TrimEntries));
        var note = Assert.Single(scenario.Goal.Timeline, evt => evt.TaskId == scenario.Developer.Id &&
            evt.Kind == ProgressKind.TaskNote && evt.Message.StartsWith(SelectedPrefix, StringComparison.Ordinal));
        Assert.StartsWith($"{SelectedPrefix}diff={Added},{Changed} declared={declaredProvenance} receipt=", note.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain(scenario.Goal.Timeline, evt => evt.TaskId == scenario.Developer.Id &&
            evt.Message.StartsWith("pre-tester-deferred-evidence declined: ", StringComparison.Ordinal));
        Assert.Empty(scenario.ExitNotes());
    }

    private static (string Baseline, string Candidate) PrepareCandidate(string worktree) => PrepareCandidate(worktree, null);

    private static (string Baseline, string Candidate) PrepareCandidate(string worktree, Action? writeBaseline)
    {
        Git(worktree, "init", "--template=");
        var project = $"tests/{Project}";
        Directory.CreateDirectory(Path.Combine(worktree, project));
        Write(worktree, $"{project}/{Project}.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        WriteTest(worktree, "ChangedBetaTests", "Runs");
        WriteTest(worktree, "DeferredGammaTests", "Runs");
        writeBaseline?.Invoke();
        var baseline = Commit(worktree, "base");
        WriteTest(worktree, "AddedAlphaTests", "Runs");
        WriteTest(worktree, "ChangedBetaTests", "RunsAgain");
        return (baseline, Commit(worktree, "candidate"));
    }

    private static void WriteTest(string worktree, string name, string method) =>
        Write(worktree, $"tests/{Project}/{name}.cs",
            $"public class {name} {{ [Xunit.Fact] public void {method}() {{}} }}");

    private static void WriteExtractedTest(string worktree, string project, string name)
    {
        var directory = project[..project.LastIndexOf('/')];
        Directory.CreateDirectory(Path.Combine(worktree, directory));
        Write(worktree, project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write(worktree, $"{directory}/{name}.cs", $"public class {name} {{ [Xunit.Fact] public void Runs() {{}} }}");
    }
}
