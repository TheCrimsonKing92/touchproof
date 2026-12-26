using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier;
using static Mcg.AgentOrchestrator.Infrastructure.FocusedEvidenceRequestResolver;

public sealed class FocusedEvidenceProjectCompileItemsTests : IDisposable
{
    private const string Project = "P/P.csproj";
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly string _kept;
    private readonly string _removed;
    private readonly string _linked;

    public FocusedEvidenceProjectCompileItemsTests()
    {
        _kept = Source("P", "KeptBravoCase");
        _removed = Source("P/Removed", "RemovedCharlieCase");
        _linked = Source("Shared", "LinkedOnlyAlphaCase");
        Source("P/bin", "BinDeltaCase");
        Source("P/Nested/obj", "ObjEchoCase");
    }

    [Theory]
    [InlineData(@"Removed\**\*.cs")]
    [InlineData("Removed/**/*.cs")]
    public void RemoveRejectsOnlyMatchingClass(string pattern)
    {
        WriteProject($"<Compile Remove='{pattern}' />");
        Assert.DoesNotContain(_removed, Files());
        Assert.False(Resolves("RemovedCharlieCase"));
        Assert.True(Resolves("KeptBravoCase"));
    }

    [Fact]
    public void UmbrellaSelectorRoutesRemovedNestedSourceToRegisteredProject()
    {
        const string root = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/";
        const string umbrella = root + "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
        const string provider = root + "ProviderEnvironment/Mcg.AgentOrchestrator.Infrastructure.ProviderEnvironment.Tests.csproj";
        var source = Source(root + "ProviderEnvironment", "ProviderDefaultTests");
        File.WriteAllText(Path.Combine(_root, provider), "<Project />");
        File.WriteAllText(Path.Combine(_root, umbrella),
            """<Project><ItemGroup><Compile Remove="ProviderEnvironment\**\*.cs" /></ItemGroup></Project>""");
        var settings = new AcceptanceGateEngineSettings
        {
            MtpInvocations = [new AcceptanceMtpInvocation { Project = provider }]
        };

        Assert.Contains(source, EnumerateFocusedEvidenceSourceFiles(_root, umbrella));
        Assert.True(FocusedEvidenceRequestResolver.TryBuildFocusedEvidenceChecks(
            "Infrastructure.Tests: FullyQualifiedName~ProviderDefaultTests", settings, _root,
            out var checks, out _, out var rejection), rejection.Detail);
        Assert.Equal(provider, Assert.Single(checks).Project);
    }

    [Fact]
    public void LinkedClassRoutesToOwnerUnlessLinkingProjectIsRequested()
    {
        const string root = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/";
        const string umbrella = root + "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
        const string conductor = root + "Conductor/Mcg.AgentOrchestrator.Infrastructure.Conductor.Tests.csproj";
        Source(root, "LandingExecutorTests");
        Directory.CreateDirectory(Path.Combine(_root, root, "Conductor"));
        File.WriteAllText(Path.Combine(_root, umbrella), "<Project />");
        File.WriteAllText(Path.Combine(_root, conductor),
            """<Project><ItemGroup><Compile Include="../LandingExecutorTests.cs" Link="LandingExecutorTests.cs" /></ItemGroup></Project>""");
        var settings = new AcceptanceGateEngineSettings
        {
            MtpInvocations = [new AcceptanceMtpInvocation { Project = conductor }]
        };

        const string filter = "FullyQualifiedName~LandingExecutorTests";
        AssertRoute("Infrastructure.Tests: " + filter, umbrella);
        AssertRoute(filter, umbrella);
        AssertRoute(conductor + ": " + filter, conductor);

        void AssertRoute(string request, string expectedProject)
        {
            Assert.True(FocusedEvidenceRequestResolver.TryBuildFocusedEvidenceChecks(
                request, settings, _root, out var checks, out _, out var rejection), rejection.Detail);
            Assert.Equal(expectedProject, Assert.Single(checks).Project);
        }
    }

    [Theory]
    [InlineData("../Shared/LinkedOnlyAlphaCase.cs")]
    [InlineData(@"..\Shared\LinkedOnlyAlphaCase.cs")]
    public void LinkedIncludeResolvesExternalClass(string path)
    {
        WriteProject("");
        Assert.False(Resolves("LinkedOnlyAlphaCase"));
        WriteProject($"<Compile Include='{path}' Link='Local.cs' />");
        Assert.Contains(_linked, Files());
        Assert.True(TryResolveFocusedEvidenceSelection(_root, Project, "LinkedOnlyAlphaCase", "LinkedOnlyAlphaCase",
            out var selection, out _));
        Assert.Equal(FocusedEvidenceTokenKind.Class, selection.Kind);
    }

    [Fact]
    public void LaterIncludeRestoresOnlyItsFile()
    {
        WriteProject("""
            <Compile Remove="**/*.cs" />
            <Compile Include="Removed/RemovedCharlieCase.cs" />
            """);
        Assert.Equal(_removed, Assert.Single(Files()));
    }

    [Theory]
    [InlineData("$(MSBuildThisFileDirectory)")]
    [InlineData("$(MSBuildProjectDirectory)/")]
    public void ReservedDirectoryResolvesBeforeLinkedInclude(string prefix)
    {
        WriteProject($"""
            <Compile Remove="{prefix}Removed/**/*.cs" />
            <Compile Include="{prefix}../Shared/LinkedOnlyAlphaCase.cs" Link="Linked.cs" />
            """);
        Assert.DoesNotContain(_removed, Files());
        Assert.Contains(_linked, Files());
    }

    [Theory]
    [InlineData("$(Other)")]
    [InlineData("@(Items)")]
    [InlineData("%(Filename)")]
    public void UnsupportedExpansionDiscardsEarlierChanges(string expression)
    {
        WriteProject($"<Compile Remove='Removed/**/*.cs' /><Compile Include='{expression}' />");
        AssertDefaults();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("<Project />")]
    [InlineData("<Project><Choose><Otherwise><ItemGroup><Compile Remove='**/*.cs' /></ItemGroup></Otherwise></Choose></Project>")]
    [InlineData("<Project><ItemGroup><Compile Remove='**/*.cs' />")]
    [InlineData("<!DOCTYPE Project><Project><ItemGroup><Compile Remove='**/*.cs' /></ItemGroup></Project>")]
    [InlineData("<Project><ItemGroup Condition='false'><Compile Remove='**/*.cs' /></ItemGroup></Project>")]
    public void DirectoryFallbackSkipsBuildOutputs(string? xml)
    {
        if (xml != null) File.WriteAllText(Path.Combine(_root, Project), xml);
        AssertDefaults();
    }

    [Fact]
    public void ExcludeOnlyFiltersTheCurrentInclude()
    {
        WriteProject("""
            <Compile Include="../Shared/**/*.cs;KeptBravoCase.cs" Exclude="../Shared/*.cs;KeptBravoCase.cs" />
            """);
        AssertDefaults();
    }

    private void AssertDefaults() =>
        Assert.Equal(Directory.EnumerateFiles(Path.Combine(_root, "P"), "*.cs", SearchOption.AllDirectories)
            .Where(path => path == _kept || path == _removed), Files());

    private IEnumerable<string> Files() => EnumerateFocusedEvidenceSourceFiles(_root, Project);

    private bool Resolves(string name) =>
        TryResolveFocusedEvidenceSelection(_root, Project, name, name, out _, out _);

    private void WriteProject(string items) =>
        File.WriteAllText(Path.Combine(_root, Project), $"<Project><ItemGroup>{items}</ItemGroup></Project>");

    private string Source(string directory, string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, directory));
        var path = Path.Combine(folder.FullName, name + ".cs");
        File.WriteAllText(path, $"public class {name} {{ [Xunit.Fact] public void Runs() {{ }} }}");
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
