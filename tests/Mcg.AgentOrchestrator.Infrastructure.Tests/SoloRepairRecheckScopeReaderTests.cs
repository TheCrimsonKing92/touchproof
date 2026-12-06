using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static SoloRepairFindingRecheckEligibilityTests;
using static SoloRepairWorkflowTests;

// Each test owns its temporary repository, worktree and repair store.
public sealed class SoloRepairRecheckScopeReaderTests
{
    private const string ScriptPath = "scripts/goal-helper.psm1";
    private const string JsonPath = "src/Sample.App/goal-settings.json";
    private const string TouchedTestPath = "tests/Sample.Tests/SoloTests.cs";
    private const string OtherTest = "Sample.Tests.OtherTests.Fails";

    [Fact]
    public void LargeDiffWithoutBuildSystemFilesResolvesDespiteUnmappedScriptAndJson()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (candidate, main, checkout) = CreateLargeDiff(fixture);
        var scope = SoloRepairRecheckScopeReader.Read(Workspace(fixture), fixture.Goal, candidate, main);

        Assert.True(scope.ChangedPaths.Count >= 80);
        Assert.False(RepositoryChangeClassifier.Classify(scope.ChangedPaths).HasBuildSystemChanges);
        Assert.Contains(ScriptPath, scope.ChangedPaths);
        Assert.Contains(JsonPath, scope.ChangedPaths);

        var roots = LaneTestSourceRootResolver.Resolve(checkout);
        var projects = ChangedFileTestClassPathMapper.TestProjectDirectories(AcceptanceGateEngineSettings.Load(checkout));
        var sources = new ImpactReplayTestSourceIndex(LaneTestSourceRootResolver.SourceFiles(checkout, roots),
            new ImpactReplayChangedSourceRouting(checkout).TestProjects, checkout);
        var classes = AcceptanceTestClassSourceScanner.Scan(checkout);
        foreach (var path in new[] { ScriptPath, JsonPath })
        {
            var mapping = ChangedFileTestClassPathMapper.Read([path], sources, classes, projects);
            Assert.Equal(ReverseDependencySelectionOutcome.Resolved, mapping.Outcome);
            Assert.Empty(mapping.TestClassNames);
        }

        Assert.Equal("resolved", scope.Reason);
        Assert.True(scope.CanSuppress);
    }

    [Fact]
    public void LargeDiffScopeAffectsOnlyFindingsItReaches()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (candidate, main, _) = CreateLargeDiff(fixture);
        var scope = SoloRepairRecheckScopeReader.Read(Workspace(fixture), fixture.Goal, candidate, main);
        var eligibility = new SoloRepairFindingRecheckEligibility(scope);
        var finding = SoloRepairReplayTests.Finding();

        var untouched = eligibility.Decide(finding with { Identity = OtherTest });
        Assert.False(untouched.Affected);
        Assert.Equal("no-hit", untouched.Reason);
        var touched = eligibility.Decide(finding);
        Assert.True(touched.Affected);
        Assert.Equal("closure-hit", touched.Reason);
        Assert.Equal(TouchedTestPath, touched.ChangedPath);
    }

    [Fact]
    public void GenuinelyUnknownScopesStayNonSuppressible()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (candidate, main, checkout) = CreateMappedWorktree(fixture);

        AssertNonSuppressible("scope-unknown:merge-base-failed", new string('f', 40));
        AssertNonSuppressible("scope-unknown:diff-failed", candidate, (_, _) => new(1, "", "diff failed"));
        fixture.Git("-C", checkout, "checkout", "--detach", main);
        AssertNonSuppressible("candidate-dirty", candidate);
        var buildCandidate = AddCandidateFile(fixture, checkout, "Directory.Build.props", "<Project />");
        AssertNonSuppressible("scope-unknown:build-system", buildCandidate);

        void AssertNonSuppressible(string reason, string revision, Func<string, string[], GitCli.GitResult>? readDiff = null)
        {
            var scope = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, revision, main, readDiff);
            Assert.Equal(reason, scope.Reason);
            Assert.False(scope.CanSuppress);
        }
    }

    [Fact]
    public void EmptyDiffRejectsCheckoutHeadMismatch()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (candidate, main, checkout) = CreateMappedWorktree(fixture);
        Assert.NotEqual(main, candidate);
        Assert.Equal(candidate, fixture.Git("-C", checkout, "rev-parse", "HEAD"));

        var mismatch = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, main, main);
        Assert.Empty(mismatch.ChangedPaths);
        Assert.Equal("candidate-dirty", mismatch.Reason);
        Assert.False(mismatch.CanSuppress);

        fixture.Git("-C", checkout, "checkout", "--detach", main);
        var match = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, main, main);
        Assert.Empty(match.ChangedPaths);
        Assert.Equal("resolved:empty-diff", match.Reason);
        Assert.True(match.CanSuppress);
    }

    [Fact]
    public void FocusedPassRetiresUntouchedFindingWhenUnmappedScriptIsInTheDiff()
    {
        using var scenario = new SoloRepairFindingRetirementTests.Scenario();
        const string path = "scripts/solo-tool.ps1";
        scenario.ReadLiveScope(knownScope: true, mappedPath: path);
        Assert.Contains(path, scenario.Scope.ChangedPaths);
        Assert.Equal("resolved", scenario.Scope.Reason);

        var untouched = scenario.OlderFinding('1');
        var touched = scenario.OlderFinding('2') with { Identity = OtherTest };
        Assert.NotEqual(scenario.Candidate, untouched.Candidate);
        scenario.Retain(untouched, touched);
        scenario.Advance();
        var untouchedCheck = Assert.Single(scenario.Launches, check => check.Finding.Key == untouched.Key);
        var touchedCheck = Assert.Single(scenario.Launches, check => check.Finding.Key == touched.Key);
        scenario.CompletePassingChecks();
        scenario.Advance();

        var reopened = new SoloBaselineRepairStore(scenario.StorePath);
        var (active, focusedRetired) = reopened.ReadRepairCandidates(scenario.Goal.Id.Value);
        Assert.Equal("passed", reopened.ReadVerifiedCheck(touchedCheck.Key, touchedCheck.ProofIdentity)?.Outcome);
        Assert.Equal(touched.Key, Assert.Single(active).Key);
        var retirement = Assert.Single(focusedRetired);
        Assert.Equal(untouched.Key, retirement.Finding.Key);
        Assert.Equal(untouchedCheck.Key, retirement.SupersedingAttempt);
    }

    private static (string Candidate, string Main, string Checkout) CreateLargeDiff(SoloAttributedFailureRouteFixture fixture)
    {
        const string appDirectory = "src/Sample.App";
        const string testProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
        var (_, main, checkout) = CreateMappedWorktree(fixture, prepareMain: _ =>
        {
            Write($"{appDirectory}/Sample.App.csproj", "<Project />");
            Write($"{appDirectory}/Seed.cs", "namespace Sample.App; public class Seed { }");
            Write(testProject, """
                <Project><ItemGroup><ProjectReference Include="../../src/Sample.App/Sample.App.csproj" /></ItemGroup></Project>
                """);
            fixture.Git("add", appDirectory, testProject);
        });

        for (var index = 0; index < 80; index++)
            Write($"{appDirectory}/Feature{index}.cs", $"namespace Sample.App; public class Feature{index} {{ }}");
        Write(ScriptPath, "function Get-GoalSetting { 'sample' }");
        Write(JsonPath, "{}");
        Write("docs/recheck.md", "A goal-sized diff.");
        Write("docs/recheck-example.md", "Example configuration.");
        fixture.Git("add", appDirectory, ScriptPath, "docs");
        fixture.Git("commit", "-m", "Add a mixed candidate diff");
        var candidate = fixture.Git("rev-parse", "HEAD");
        fixture.Git("-C", checkout, "checkout", "--detach", candidate);
        return (candidate, main, checkout);

        void Write(string path, string contents)
        {
            var absolute = Path.Combine(fixture.Repo, path);
            Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
            File.WriteAllText(absolute, contents);
        }
    }
}
