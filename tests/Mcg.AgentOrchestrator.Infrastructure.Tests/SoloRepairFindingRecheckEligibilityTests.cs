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
        var finding = SoloRepairReplayTests.Finding();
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
            SoloRepairReplayTests.Finding() with { Identity = "Sample.Tests.OtherTests.Fails" }));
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

    [Fact]
    public void LiveSelectionRequiresEveryChangedPathToBeMapped()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (candidate, main, checkout) = CreateMappedWorktree(fixture);

        var other = SoloRepairReplayTests.Finding() with { Identity = "Sample.Tests.OtherTests.Fails" };
        var mapped = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, candidate, main);
        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, mapped.Selection.Outcome);
        Assert.False(new SoloRepairFindingRecheckEligibility(mapped).IsAffected(other));

        File.WriteAllText(Path.Combine(fixture.Repo, "unmapped.txt"), "No test mapping.");
        fixture.Git("add", "unmapped.txt");
        fixture.Git("commit", "-m", "Add a path without a mapping");
        candidate = fixture.Git("rev-parse", "HEAD");
        fixture.Git("-C", checkout, "checkout", "--detach", candidate);

        var unmapped = SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, candidate, main);
        Assert.Equal(ReverseDependencyDegradationKind.ChangedFileUnmapped, unmapped.Selection.DegradationKind);
        Assert.True(new SoloRepairFindingRecheckEligibility(unmapped).IsAffected(other));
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
        Assert.True(clean.CanSuppress);
        Assert.Equal(1L, cleanLaunches.Count("status"));

        File.AppendAllText(Path.Combine(checkout, TestPath), "\n// Uncommitted edit.\n");
        var (dirty, dirtyLaunches) = FixtureGitLaunchBudget.Measure("dirty scope",
            () => SoloRepairRecheckScopeReader.Read(workspace, fixture.Goal, candidate, main));
        Assert.True(dirty.DiffKnown);
        Assert.False(dirty.CanSuppress);
        Assert.Equal(ReverseDependencyTestSelection.Unavailable.Outcome, dirty.Selection.Outcome);
        Assert.Empty(dirty.TestSources);
        Assert.Equal(1L, dirtyLaunches.Count("status"));
    }

    private static (string Candidate, string Main, string Checkout) CreateMappedWorktree(SoloAttributedFailureRouteFixture fixture)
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
        fixture.Git("commit", "-m", "Declare both test classes on main");
        var main = fixture.Git("rev-parse", "HEAD");

        fixture.Git("checkout", "-b", "mapped-test");
        File.AppendAllText(Path.Combine(fixture.Repo, TestPath), "\n// Change the known test source.\n");
        fixture.Git("add", TestPath);
        fixture.Git("commit", "-m", "Change one test class");
        var candidate = fixture.Git("rev-parse", "HEAD");
        var checkout = GoalWorktreeLayout.WorktreePath(fixture.Repo, fixture.Goal.Id);
        fixture.Git("worktree", "add", "--detach", checkout, candidate);
        return (candidate, main, checkout);
    }

    private static bool IsAffected(IReadOnlyList<string> paths, ReverseDependencyTestSelection selection,
        SoloRepairFinding? finding = null) =>
        new SoloRepairFindingRecheckEligibility(new(true, paths, selection, TestSources))
            .IsAffected(finding ?? SoloRepairReplayTests.Finding());
}
