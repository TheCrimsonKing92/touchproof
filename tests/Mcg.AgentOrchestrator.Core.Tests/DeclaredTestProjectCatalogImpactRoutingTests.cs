using Mcg.AgentOrchestrator.Core;

public sealed class DeclaredTestProjectCatalogImpactRoutingTests
{
    private const string Core = "tests/Mcg.AgentOrchestrator.Core.Tests/Mcg.AgentOrchestrator.Core.Tests.csproj";
    private const string InfrastructureRoot = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/";
    private const string Infrastructure = InfrastructureRoot + "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
    private const string Acceptance = InfrastructureRoot + "Acceptance/Mcg.AgentOrchestrator.Infrastructure.Acceptance.Tests.csproj";
    private const string Cli = InfrastructureRoot + "Cli/Mcg.AgentOrchestrator.Infrastructure.Cli.Tests.csproj";
    private const string ProviderEnvironment = InfrastructureRoot + "ProviderEnvironment/Mcg.AgentOrchestrator.Infrastructure.ProviderEnvironment.Tests.csproj";
    private const string Execution = InfrastructureRoot + "Execution/Mcg.AgentOrchestrator.Infrastructure.Execution.Tests.csproj";
    private const string OwnerConsole = InfrastructureRoot + "OwnerConsole/Mcg.AgentOrchestrator.Infrastructure.OwnerConsole.Tests.csproj";
    private const string StorageRetention = InfrastructureRoot + "StorageRetention/Mcg.AgentOrchestrator.Infrastructure.StorageRetention.Tests.csproj";
    private const string RealProcessShardProbe = InfrastructureRoot + "Fixtures/RealProcessShardProbe/Mcg.AgentOrchestrator.RealProcessShardProbe.csproj";
    private const string TestAnalyzers = "tests/Mcg.TestAnalyzers.Tests/Mcg.TestAnalyzers.Tests.csproj";
    private const string HeapOwnerReport = "tests/Mcg.ConductorHeapOwnerReport.Tests/Mcg.ConductorHeapOwnerReport.Tests.csproj";

    private static readonly string[] FullImpactProjects =
        [Core, Infrastructure, Acceptance, ProviderEnvironment, Cli, OwnerConsole, StorageRetention];

    [Theory]
    [InlineData(Core, Core, "focused changed core tests", RepositoryTestProject.Core, true)]
    [InlineData(Infrastructure, Infrastructure, "focused changed infrastructure tests", RepositoryTestProject.Infrastructure, true)]
    [InlineData(Acceptance, Acceptance, "focused acceptance execution owner tests", RepositoryTestProject.Acceptance, true)]
    [InlineData(Cli, Cli, "focused changed cli tests", RepositoryTestProject.Cli, true)]
    [InlineData(OwnerConsole, OwnerConsole, "focused changed owner console tests", RepositoryTestProject.OwnerConsole, true)]
    [InlineData(StorageRetention, StorageRetention, "focused changed storage retention tests", RepositoryTestProject.StorageRetention, true)]
    [InlineData(ProviderEnvironment, Infrastructure, "focused changed infrastructure tests", RepositoryTestProject.Infrastructure, true)]
    [InlineData(Execution, Infrastructure, "focused changed infrastructure tests", RepositoryTestProject.Infrastructure, true)]
    [InlineData(RealProcessShardProbe, Infrastructure, "infrastructure tests", RepositoryTestProject.Infrastructure, false)]
    public void ChangedTestSourceSelectsItsBaselineCheck(string changedProject, string expectedProject,
        string checkName, RepositoryTestProject identity, bool focused)
    {
        using var repository = new ImpactRoutingRepository();
        var source = repository.AddTestSource(changedProject);

        var plan = RepositoryTestImpactPlanner.Plan([source], repository.Root);

        Assert.False(plan.RequiresBroadVerification);
        var check = Assert.Single(plan.Checks);
        Assert.Equal(identity, check.TestProject);
        Assert.Equal(checkName, check.Name);
        string[] expectedCommand = ["dotnet", "test", "--project", expectedProject, "--verbosity", "minimal"];
        if (focused)
            expectedCommand = [.. expectedCommand, "--filter", "FullyQualifiedName~CatalogRoutingTests"];
        Assert.Equal(expectedCommand, check.Command);
    }

    [Theory]
    [InlineData(TestAnalyzers)]
    [InlineData(HeapOwnerReport)]
    public void ChangedTestSourceSelectsTheBaselineFullImpactPlan(string changedProject)
    {
        using var repository = new ImpactRoutingRepository();
        var source = repository.AddTestSource(changedProject);

        var plan = RepositoryTestImpactPlanner.Plan([source], repository.Root);

        Assert.True(plan.RequiresBroadVerification);
        Assert.Equal(FullImpactProjects, plan.Checks.Select(check => check.Command[3]));
    }

    [Fact]
    public void SharedSourceSelectsTheSyntheticFallbackProjectAndItsTestClass()
    {
        using var repository = new ImpactRoutingRepository();
        const string sharedSource = "src/Mcg.AgentOrchestrator.Core/CatalogSharedInput.cs";
        const string project = InfrastructureRoot + "Synthetic/Mcg.AgentOrchestrator.Infrastructure.Synthetic.Tests.csproj";
        const string testClass = "CatalogSharedInputTests";
        var declaration = new DeclaredTestProjectCatalog.Project(project, ImpactCheck: "synthetic tests",
            PolicyShardCheck: true, ExtractedInfrastructure: true, ShardInputs: DeclaredTestProjectCatalog.ShardDependencies.Core,
            SharesInfrastructureFallback: true);
        var catalog = DeclaredTestProjectCatalog.Default.WithProject(declaration);
        repository.Write("src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj", "<Project />");
        repository.Write(sharedSource, "public class CatalogSharedInput {}");
        repository.Write(project, """
            <Project><ItemGroup>
              <ProjectReference Include="../../../src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj" />
            </ItemGroup></Project>
            """);
        repository.Write(declaration.Prefix + testClass + ".cs", """
            public class CatalogSharedInputTests
            {
                [Xunit.Fact] public void ReadsSharedInput() { _ = new CatalogSharedInput(); }
            }
            """);

        var plan = RepositoryTestImpactPlanner.Plan(RepositoryChangeClassifier.Classify([sharedSource]),
            repository.Root, sourceTexts: null, catalog: catalog);
        var check = Assert.Single(plan.Checks, item => item.Command.Contains(project));
        Assert.Equal("focused reverse-dependent synthetic tests", check.Name);
        Assert.Equal(testClass, Assert.Single(check.TestClassSelections!));
        Assert.Equal("FullyQualifiedName~CatalogSharedInputTests", check.Command[^1]);

        var selection = ReverseDependencyTestImpactReader.Read(repository.Root, [sharedSource], catalog: catalog);
        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, selection.Outcome);
        var selectedProject = Assert.Single(selection.TestClassesByProject!);
        Assert.Equal(project, selectedProject.Key);
        Assert.Equal(testClass, Assert.Single(selectedProject.Value));

        var recheck = RepositoryRecheckTestSelection.Read(repository.Root, [sharedSource], sourceTexts: null, catalog: catalog);
        Assert.True(recheck.Resolved, recheck.Reason);
        Assert.Equal(testClass, Assert.Single(recheck.TestClasses));
        var recheckProject = Assert.Single(recheck.TestClassesByProject!);
        Assert.Equal(project, recheckProject.Key);
        Assert.Equal(testClass, Assert.Single(recheckProject.Value));
    }

    private sealed class ImpactRoutingRepository : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("mcg-catalog-routing-");
        internal string Root => _directory.FullName;

        internal ImpactRoutingRepository()
        {
            foreach (var project in FullImpactProjects.Concat([Execution, RealProcessShardProbe, TestAnalyzers, HeapOwnerReport]))
                Write(project, "<Project />");
        }

        internal string AddTestSource(string project)
        {
            var source = project[..(project.LastIndexOf('/') + 1)] + "CatalogRoutingTests.cs";
            Write(source, "public class CatalogRoutingTests { [Xunit.Fact] public void Example() {} }");
            return source;
        }

        internal void Write(string path, string content)
        {
            var fullPath = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content);
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
