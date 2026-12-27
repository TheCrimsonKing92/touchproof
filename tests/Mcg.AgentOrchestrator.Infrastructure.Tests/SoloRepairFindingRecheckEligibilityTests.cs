using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static SoloRepairWorkflowTests;

public sealed class SoloRepairFindingRecheckEligibilityTests
{
    private const string TestPath = "tests/Sample.Tests/SoloTests.cs";
    private const string TestClass = "Sample.Tests.SoloTests";
    private const string ProductionPath = "src/Other.cs";
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> TestSources =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [TestClass] = [TestPath] };

    [Theory]
    [InlineData(TestPath, false, "affected", "closure-hit", TestPath)]
    [InlineData(ProductionPath, true, "affected", "closure-hit", ProductionPath)]
    [InlineData(ProductionPath, false, "suppressed", "no-hit", null)]
    public void ScopeLogRecordsEachFindingDecision(
        string changedPath, bool selectClass, string outcome, string reason, string? hitPath)
    {
        using var scenario = new SoloRepairFindingRetirementTests.Scenario();
        const string otherClass = "Sample.Tests.OtherTests";
        scenario.Scope = new(true, [changedPath], ReverseDependencyTestSelection.Resolved(selectClass ? [TestClass] : []),
            new Dictionary<string, IReadOnlyList<string>>(TestSources, StringComparer.Ordinal)
            {
                [otherClass] = ["tests/Sample.Tests/OtherTests.cs"]
            }) { Reason = "resolved" };
        var finding = scenario.OlderFinding('1');
        var other = scenario.Finding(scenario.Candidate, "other") with { Identity = otherClass + ".Fails" };
        scenario.Retain(finding);
        scenario.Advance();
        Assert.Single(scenario.Launches);
        scenario.CompletePassingChecks();
        scenario.Retain(other);
        scenario.Advance();
        scenario.AdmissionDeclined();
        Assert.Equal(1, scenario.ScopeReads);

        var rows = scenario.ReadScopeLog().Where(row => row.TryGetProperty("record", out var record) &&
            record.GetString() == "finding").ToArray();
        Assert.Equal(2, rows.Length);
        foreach (var row in rows)
        {
            Assert.Equal(scenario.Goal.Id.Value, row.GetProperty("goalId").GetString());
            Assert.Equal(scenario.Candidate, row.GetProperty("candidate").GetString());
            Assert.Equal(scenario.Main, row.GetProperty("mainRevision").GetString());
        }
        var first = Assert.Single(rows, row => row.GetProperty("findingKey").GetString() == finding.Key);
        Assert.Equal(finding.Identity, first.GetProperty("findingIdentity").GetString());
        Assert.Equal(outcome, first.GetProperty("outcome").GetString());
        Assert.Equal(reason, first.GetProperty("reason").GetString());
        Assert.Equal(hitPath, first.GetProperty("changedPath").GetString());
        var second = Assert.Single(rows, row => row.GetProperty("findingKey").GetString() == other.Key);
        Assert.Equal(other.Identity, second.GetProperty("findingIdentity").GetString());
        Assert.Equal("suppressed", second.GetProperty("outcome").GetString());
        Assert.Equal("no-hit", second.GetProperty("reason").GetString());
    }

    [Fact]
    public void ScopeLogAttributesMultiFileClosureHitToTheSelectingFile()
    {
        using var scenario = new SoloRepairFindingRetirementTests.Scenario();
        const string rulePath = "tools/solo-rule.json";
        scenario.ReadLiveScope(knownScope: true, fixture =>
        {
            var testFile = Path.Combine(fixture.Repo, TestPath);
            const string declaration = "public class SoloTests {";
            File.WriteAllText(testFile, File.ReadAllText(testFile).Replace(declaration,
                $"{declaration}\n    public const string RulePath = \"{rulePath}\";", StringComparison.Ordinal));
            fixture.Git("add", TestPath);
        }, rulePath);
        Assert.True(scenario.Scope.CanSuppress);
        Assert.Contains(TestClass, scenario.Scope.Selection.TestClassNames);
        Assert.Contains("notes.md", scenario.Scope.ChangedPaths);
        Assert.Contains(rulePath, scenario.Scope.ChangedPaths);
        Assert.DoesNotContain(TestPath, scenario.Scope.ChangedPaths);

        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        scenario.Advance();
        Assert.Single(scenario.Launches);
        scenario.CompletePassingChecks();
        scenario.Advance();

        var row = Assert.Single(scenario.ReadScopeLog(), entry => entry.GetProperty("record").GetString() == "finding");
        Assert.Equal(finding.Key, row.GetProperty("findingKey").GetString());
        Assert.Equal("affected", row.GetProperty("outcome").GetString());
        Assert.Equal("closure-hit", row.GetProperty("reason").GetString());
        Assert.Equal(rulePath, row.GetProperty("changedPath").GetString());
    }

    [Fact]
    public void ResolvedDiffAffectsOnlySelectedClassesAndChangedTestFiles()
    {
        Assert.False(IsAffected([ProductionPath], ReverseDependencyTestSelection.Resolved(["Sample.Tests.OtherTests"])));
        Assert.True(IsAffected([ProductionPath], ReverseDependencyTestSelection.Resolved([TestClass])));
        Assert.True(IsAffected([ProductionPath], ReverseDependencyTestSelection.Resolved(["SoloTests"])));
        Assert.True(IsAffected(["TESTS\\Sample.Tests\\SoloTests.cs", "tests/Sample.Tests/Renamed.cs"],
            ReverseDependencyTestSelection.Resolved([])));
    }

    [Theory]
    [InlineData("abandoned")]
    [InlineData("unreadable")]
    [InlineData("unavailable")]
    [InlineData("unmapped changed path")]
    public void IncompleteMappingRequiresRecheck(string reason)
    {
        var selection = reason switch
        {
            "abandoned" => ReverseDependencyTestSelection.Abandoned(ReverseDependencyDegradationKind.ChangedSourceFileCount, reason),
            "unreadable" => ReverseDependencyTestSelection.Unreadable(reason),
            "unavailable" => ReverseDependencyTestSelection.Unavailable,
            "unmapped changed path" => ReverseDependencyTestSelection.Abandoned(ReverseDependencyDegradationKind.ChangedFileUnmapped, reason),
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };
        Assert.True(IsAffected([ProductionPath], selection));
    }

    [Fact]
    public void UnknownDiffAndMissingTestSourceMappingRequireRecheck()
    {
        var finding = SoloRepairReplaySupport.Finding();
        Assert.True(new SoloRepairFindingRecheckEligibility(SoloRepairRecheckScope.Unknown).IsAffected(finding));
        Assert.True(IsAffected([ProductionPath], ReverseDependencyTestSelection.Resolved([]),
            finding with { Identity = "Unmapped.Tests.UnknownTests.Fails" }));
        Assert.False(IsAffected([], ReverseDependencyTestSelection.Unavailable));
    }

    [Theory]
    [InlineData("Directory.Build.props")]
    [InlineData("src/Directory.Build.targets")]
    [InlineData("Directory.Build.rsp")]
    [InlineData("Directory.Packages.props")]
    [InlineData("global.json")]
    [InlineData("NuGet.Config")]
    public void SharedBuildConfigurationAffectsEveryFinding(string path)
    {
        Assert.True(IsAffected([path], ReverseDependencyTestSelection.Resolved([])));
        Assert.True(IsAffected([path], ReverseDependencyTestSelection.Resolved([]),
            SoloRepairReplaySupport.Finding() with { Identity = "Sample.Tests.OtherTests.Fails" }));
    }

    [Fact]
    public void LiveDiffUsesTheMergeBaseAndIncludesBothSidesOfARename()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        fixture.Git("checkout", "main");
        File.WriteAllText(Path.Combine(fixture.Repo, "Directory.Build.props"), "<Project />");
        fixture.Git("add", "Directory.Build.props");
        fixture.Git("commit", "-m", "Change shared build on main");
        var main = fixture.Git("rev-parse", "HEAD");

        fixture.Git("checkout", "-b", "rename-test", fixture.Context.MainSha);
        const string renamedPath = "tests/Sample.Tests/Renamed.cs";
        fixture.Git("mv", TestPath, renamedPath);
        fixture.Git("commit", "-m", "Rename the test on the candidate");
        var candidate = fixture.Git("rev-parse", "HEAD");

        var scope = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, candidate, main);
        Assert.True(scope.DiffKnown);
        Assert.Equal(new[] { renamedPath, TestPath }, scope.ChangedPaths.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("tests/Sample.Tests/unmapped.txt", true)]
    [InlineData("tests/Sample.Tests.Other/unmapped.txt", false)]
    [InlineData("src/Unmapped.vb", false)]
    [InlineData("scripts/Unmapped.psm1", false)]
    [InlineData("scripts/Unmapped.psd1", false)]
    [InlineData("scripts/Unmapped.ps1", false)]
    [InlineData("config/unmapped.json", false)]
    public void LiveSelectionBoundsUnmappedPathsByTestProjectOwnership(string path, bool affectsOtherTest)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (_, main, checkout) = CreateMappedWorktree(fixture);

        var other = SoloRepairReplaySupport.Finding() with { Identity = "Sample.Tests.OtherTests.Fails" };
        var candidate = AddCandidateFile(fixture, checkout, path, "No test mapping.");

        var scope = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, candidate, main);
        Assert.Equal("resolved", scope.Reason);
        Assert.True(scope.CanSuppress);
        Assert.Null(scope.Selection.DegradationKind);
        var decision = new SoloRepairFindingRecheckEligibility(scope).Decide(other);
        Assert.Equal(affectsOtherTest, decision.Affected);
        Assert.Equal(affectsOtherTest ? "closure-hit" : "no-hit", decision.Reason);
        Assert.Equal(affectsOtherTest ? path : null, decision.ChangedPath);
    }

    [Fact]
    public void LargeMixedDiffSuppressesOnlyFindingsOutsideTheMappedImpact()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (_, main, checkout) = CreateMappedWorktree(fixture);
        var docs = Directory.CreateDirectory(Path.Combine(fixture.Repo, "docs")).FullName;
        for (var index = 0; index < 80; index++)
            File.WriteAllText(Path.Combine(docs, $"note-{index}.md"), "Documentation outside test roots.");
        fixture.Git("add", "docs");
        fixture.Git("commit", "-m", "Add documentation to the candidate diff");
        var candidate = fixture.Git("rev-parse", "HEAD");
        fixture.Git("-C", checkout, "checkout", "--detach", candidate);

        var scope = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, candidate, main);

        Assert.Equal(81, scope.ChangedPaths.Count);
        Assert.Contains("docs/note-0.md", scope.ChangedPaths);
        Assert.False(RepositoryChangeClassifier.Classify(scope.ChangedPaths).HasBuildSystemChanges);
        Assert.Equal("resolved", scope.Reason);
        Assert.True(scope.CanSuppress);
        var eligibility = new SoloRepairFindingRecheckEligibility(scope);
        var finding = SoloRepairReplaySupport.Finding();
        Assert.True(eligibility.IsAffected(finding));
        Assert.False(eligibility.IsAffected(finding with { Identity = "Sample.Tests.OtherTests.Fails" }));
    }

    [Fact]
    public void LiveScopeReportsRevisionDiffAndExceptionExits()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var main = fixture.Context.MainSha;
        var candidate = fixture.Context.CandidateSha;

        AssertReason("scope-unknown:invalid-revision", "invalid", main);
        AssertReason("scope-unknown:merge-base-failed", new string('f', 40), main);
        var tree = fixture.Context.CandidateTreeSha;
        var left = fixture.Git("commit-tree", tree, "-p", main, "-m", "Left ancestor");
        var right = fixture.Git("commit-tree", tree, "-p", main, "-m", "Right ancestor");
        var leftMerge = fixture.Git("commit-tree", tree, "-p", left, "-p", right, "-m", "Left merge");
        var rightMerge = fixture.Git("commit-tree", tree, "-p", right, "-p", left, "-m", "Right merge");
        AssertReason("scope-unknown:merge-base-output", leftMerge, rightMerge);

        AssertReason("scope-unknown:diff-failed", candidate, main, (_, _) => new(1, "", "diff failed"));
        AssertReason("scope-unknown:diff-output", candidate, main, (_, _) => new(0, "README.md", ""));
        AssertReason("scope-unknown:exception:IOException", candidate, main, (_, _) => throw new IOException("diff read failed"));

        void AssertReason(string expected, string branch, string integration,
            Func<string, string[], GitCli.GitResult>? readDiff = null)
        {
            var scope = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, branch, integration, readDiff);
            Assert.Equal(expected, scope.Reason);
            Assert.False(scope.DiffKnown);
            Assert.False(scope.CanSuppress);
        }
    }

    [Fact]
    public void LiveScopeReportsEmptyBuildMissingAndUnresolvedExits()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var candidate = fixture.Context.CandidateSha;
        var main = fixture.Context.MainSha;
        var empty = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, main, main);
        Assert.Equal("resolved:empty-diff", empty.Reason);
        Assert.True(empty.CanSuppress);
        var missing = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, candidate, main);
        Assert.Equal("scope-unknown:candidate-missing", missing.Reason);
        Assert.False(missing.CanSuppress);

        var checkout = GoalWorktreeLayout.WorktreePath(fixture.Repo, fixture.Goal.Id);
        fixture.Git("worktree", "add", "--detach", checkout, candidate);
        var unresolved = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, candidate, main);
        Assert.Equal("scope-unknown:selection-abandoned", unresolved.Reason);
        Assert.False(unresolved.CanSuppress);

        candidate = AddCandidateFile(fixture, checkout, "Directory.Build.props", "<Project />");
        var build = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, candidate, main);
        Assert.Equal("scope-unknown:build-system", build.Reason);
        Assert.True(new SoloRepairFindingRecheckEligibility(build).IsAffected(SoloRepairReplaySupport.Finding()));
    }

    [Fact]
    public void LiveSupportChangeRequiringFullRunReportsItsPath()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (_, main, checkout) = CreateMappedWorktree(fixture);
        const string path = "tests/Sample.Tests/Support.cs";
        var candidate = AddCandidateFile(fixture, checkout, path, """
            using System.Runtime.CompilerServices;
            public static class Support { [ModuleInitializer] internal static void Initialize() { } }
            """);

        var scope = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, candidate, main);

        Assert.Equal($"abandoned:support-full-run:{path}", scope.Reason);
        Assert.False(scope.CanSuppress);
    }

    [Fact]
    public void LiveScopeChecksStatusOnceAndRejectsDirtyWorktree()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (candidate, main, checkout) = CreateMappedWorktree(fixture);

        var (clean, cleanLaunches) = FixtureGitLaunchBudget.Measure("clean scope",
            () => SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, candidate, main));
        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, clean.Selection.Outcome);
        Assert.Equal("resolved", clean.Reason);
        Assert.True(clean.CanSuppress);
        Assert.Equal(1L, cleanLaunches.Count("status"));

        File.AppendAllText(Path.Combine(checkout, TestPath), "\n// Uncommitted edit.\n");
        var (dirty, dirtyLaunches) = FixtureGitLaunchBudget.Measure("dirty scope",
            () => SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, candidate, main));
        Assert.True(dirty.DiffKnown);
        Assert.Equal("candidate-dirty", dirty.Reason);
        Assert.False(dirty.CanSuppress);
        Assert.Equal(ReverseDependencyTestSelection.Unavailable.Outcome, dirty.Selection.Outcome);
        Assert.Empty(dirty.TestSources);
        Assert.Equal(1L, dirtyLaunches.Count("status"));
    }

    internal static string AddCandidateFile(SoloAttributedFailureRouteFixture fixture, string checkout, string path, string content)
    {
        var absolutePath = Path.Combine(fixture.Repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
        File.WriteAllText(absolutePath, content);
        fixture.Git("add", path);
        fixture.Git("commit", "-m", $"Change {path}");
        var candidate = fixture.Git("rev-parse", "HEAD");
        fixture.Git("-C", checkout, "checkout", "--detach", candidate);
        return candidate;
    }

    internal static (string Candidate, string Main, string Checkout) CreateMappedWorktree(SoloAttributedFailureRouteFixture fixture,
        string changedTestPath = TestPath, Action<SoloAttributedFailureRouteFixture>? prepareMain = null)
    {
        fixture.Git("checkout", "main");
        const string manifest = "config/acceptance-manifest.json";
        var manifestPath = Path.Combine(fixture.Repo, manifest);
        File.WriteAllText(manifestPath, File.ReadAllText(manifestPath).Replace("\"slotCount\": 1",
            "\"laneTestSourceRoots\": [\"tests/Sample.Tests\"], \"slotCount\": 1", StringComparison.Ordinal));
        const string otherTestPath = "tests/Sample.Tests/OtherTests.cs";
        File.WriteAllText(Path.Combine(fixture.Repo, otherTestPath), """
            namespace Sample.Tests;
            public class OtherTests { [Xunit.Fact] public void Fails() { } }
            """);
        fixture.Git("add", manifest, otherTestPath);
        prepareMain?.Invoke(fixture);
        fixture.Git("commit", "-m", "Declare both test classes on main");
        var main = fixture.Git("rev-parse", "HEAD");

        fixture.Git("checkout", "-b", "mapped-test");
        File.AppendAllText(Path.Combine(fixture.Repo, changedTestPath), "\n// Change the known test source.\n");
        fixture.Git("add", changedTestPath);
        fixture.Git("commit", "-m", "Change one test class");
        var candidate = fixture.Git("rev-parse", "HEAD");
        var checkout = GoalWorktreeLayout.WorktreePath(fixture.Repo, fixture.Goal.Id);
        fixture.Git("worktree", "add", "--detach", checkout, candidate);
        return (candidate, main, checkout);
    }

    private static bool IsAffected(IReadOnlyList<string> paths, ReverseDependencyTestSelection selection,
        SoloRepairFinding? finding = null) =>
        new SoloRepairFindingRecheckEligibility(new(true, paths, selection, TestSources))
            .IsAffected(finding ?? SoloRepairReplaySupport.Finding());
}
