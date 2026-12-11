using Mcg.AgentOrchestrator.Infrastructure;

[LiveTreeStructural]
public sealed class IsolationTraitLanePlanFixtureTests : IDisposable
{
    private const string ProjectDirectory = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests";
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("trait-lane-plan-");

    [Fact]
    public void NewTaggedAndUntaggedClassesUseExistingManifest()
    {
        var (settings, manifestPath, manifest) = CreateRepository();
        WriteClass("BeforeTests", "");
        var before = AcceptanceInfrastructureLaneResolver.ResolveExecution(settings, root.FullName);
        Assert.Empty(AcceptanceLaneMembership.LanesIncluding(
            before.Lanes.Where(lane => !lane.AllowsEmptySelection).ToArray(), "Fixture.NewTaggedTests"));

        WriteClass("NewTaggedTests", """[Xunit.Trait("Isolation", "EnvMutation")]""");
        WriteClass("NewUntaggedTests", "");
        var outside = Directory.CreateDirectory(Path.Combine(root.FullName, ProjectDirectory, "SeparateProject"));
        File.WriteAllText(Path.Combine(outside.FullName, "OutsideTests.cs"),
            """namespace Fixture; public class OutsideTests { [Xunit.Fact] public void Runs() {} }""");
        var census = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, root.FullName);
        Assert.DoesNotContain(census, item => item.FullName == "Fixture.OutsideTests");
        var plan = AcceptanceInfrastructureLaneResolver.ResolveExecution(settings, root.FullName);
        var tagged = Assert.Single(AcceptanceLaneMembership.LanesIncluding(plan.Lanes, "Fixture.NewTaggedTests"));
        Assert.StartsWith("EnvMutation ", tagged.Name, StringComparison.Ordinal);
        Assert.Equal(["xunit:EnvMutation"], tagged.ExclusiveResourceKeys);
        Assert.StartsWith("Balanced ",
            Assert.Single(AcceptanceLaneMembership.LanesIncluding(plan.Lanes, "Fixture.NewUntaggedTests")).Name,
            StringComparison.Ordinal);
        Assert.Equal(manifest, File.ReadAllBytes(manifestPath));
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("envmutation")]
    [InlineData("")]
    public void InvalidIsolationValueNamesClassAndValue(string value)
    {
        var (settings, _, _) = CreateRepository();
        WriteClass("InvalidTests", $"[Xunit.Trait(\"Isolation\", \"{value}\")]");
        var error = Assert.Throws<InvalidDataException>(() =>
            AcceptanceInfrastructureLaneResolver.ResolveExecution(settings, root.FullName));
        Assert.Contains("Fixture.InvalidTests", error.Message, StringComparison.Ordinal);
        Assert.Contains($"unconfigured isolation constraint '{value}'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MethodTraitReportsTheMethodAndClass()
    {
        var (settings, _, _) = CreateRepository();
        WriteClass("MethodTraitTests", "", """[Xunit.Trait("Isolation", "EnvMutation")]""");
        var error = Assert.Throws<InvalidDataException>(() =>
            AcceptanceInfrastructureLaneResolver.ResolveExecution(settings, root.FullName));
        Assert.Contains("Fixture.MethodTraitTests", error.Message, StringComparison.Ordinal);
        Assert.Contains("'Runs'", error.Message, StringComparison.Ordinal);
        Assert.Contains("Move Isolation to the test class", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CollectionWithDifferentDestinationsReportsItsMembers()
    {
        var (settings, _, _) = CreateRepository();
        const string collection = """[Xunit.Collection("FixtureCollection")]""";
        WriteClass("TaggedTests", collection + """[Xunit.Trait("Isolation", "EnvMutation")]""");
        WriteClass("UntaggedTests", collection);
        var error = Assert.Throws<InvalidDataException>(() =>
            AcceptanceInfrastructureLaneResolver.ResolveExecution(settings, root.FullName));
        foreach (var value in new[] { "FixtureCollection", "Fixture.TaggedTests", "Fixture.UntaggedTests", "EnvMutation", "Balanced" })
            Assert.Contains(value, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameCollectionNameAcrossProjectsIsPackedIndependently(bool bothConstrained)
    {
        var (settings, _, _) = CreateRepository();
        const string collection = """[Xunit.Collection("FixtureCollection")]""";
        const string isolation = """[Xunit.Trait("Isolation", "EnvMutation")]""";
        WriteClass("FirstProjectTests", collection + isolation);
        var secondProject = Path.Combine(ProjectDirectory, "SeparateProject");
        Directory.CreateDirectory(Path.Combine(root.FullName, secondProject));
        var secondProjectPath = Path.Combine(root.FullName, secondProject, "Separate.Tests.csproj");
        File.WriteAllText(secondProjectPath, """<Project Sdk="Microsoft.NET.Sdk" />""");
        WriteClass("SecondProjectTests", bothConstrained ? collection + isolation : collection,
            projectDirectory: secondProject);

        var first = Assert.Single(AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, root.FullName));
        var secondSources = ImpactReplayChangedSourceRouting.ReadTestProject(secondProjectPath)!.Sources.ToArray();
        var second = Assert.Single(AcceptanceTestClassSourceScanner.ScanWithLaneConstants(root.FullName, secondSources,
            sourceTexts: null, testProjectPath: secondProjectPath));
        Assert.Equal("FixtureCollection", first.Collection);
        Assert.Equal(first.Collection, second.Collection);

        var plan = AcceptanceBalancedLaneExpander.Expand(settings.InfrastructureTestLanes, [first, second],
            new Dictionary<string, double>(), settings.BalancedLanePool!);
        var firstLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(plan.Lanes, first.FullName));
        var secondLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(plan.Lanes, second.FullName));
        Assert.Equal("EnvMutation 1", firstLane.Name);
        Assert.Equal(bothConstrained ? "EnvMutation 2" : "Balanced 1", secondLane.Name);
    }

    private (AcceptanceGateEngineSettings Settings, string ManifestPath, byte[] Manifest) CreateRepository()
    {
        var manifest = File.ReadAllBytes(Path.Combine(InfrastructureTestSupport.FindRepositoryRoot(), "config", "acceptance-manifest.json"));
        Directory.CreateDirectory(Path.Combine(root.FullName, "config"));
        var manifestPath = Path.Combine(root.FullName, "config", "acceptance-manifest.json");
        File.WriteAllBytes(manifestPath, manifest);
        Directory.CreateDirectory(Path.Combine(root.FullName, ProjectDirectory));
        File.WriteAllText(Path.Combine(root.FullName, ProjectDirectory, "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup><Compile Remove="SeparateProject/**/*.cs" /></ItemGroup>
            </Project>
            """);
        return (AcceptanceGateEngineSettings.Load(root.FullName), manifestPath, manifest);
    }

    private void WriteClass(string name, string classAttributes, string methodAttributes = "",
        string projectDirectory = ProjectDirectory) =>
        File.WriteAllText(Path.Combine(root.FullName, projectDirectory, name + ".cs"), $$"""
            namespace Fixture;
            {{classAttributes}}
            public sealed class {{name}}
            {
                {{methodAttributes}}
                [Xunit.Fact] public void Runs() {}
            }
            """);

    public void Dispose() => root.Delete(recursive: true);
}
