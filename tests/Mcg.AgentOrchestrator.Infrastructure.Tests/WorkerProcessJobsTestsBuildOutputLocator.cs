[Xunit.Collection(TestCollections.EnvMutation)]
[Xunit.Trait("Isolation", "EnvMutation")]
public sealed class WorkerProcessJobsTestsBuildOutputLocator
{
    private const string Project = "SiblingProbe";
    private const string Configuration = "Debug";

    [Fact]
    public void Copied_closure_Uses_build_root_and_reports_missing_paths_when_unset()
    {
        using var fixture = new LocatorFixture();
        var closure = fixture.CreateClosure();
        var output = fixture.CreateOutput("bin");
        Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable,
            Path.Combine(fixture.Root, "bin"));

        var found = TestBuildOutputLocator.Locate(Project, Configuration, closure);

        Assert.Equal(output, found.Directory);
        Assert.Equal([Path.Combine(fixture.Root, Project, Configuration), output], found.TriedPaths);

        Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable, null);
        var missing = TestBuildOutputLocator.Locate(Project, Configuration, closure);

        Assert.Null(missing.Directory);
        Assert.Equal([Path.Combine(fixture.Root, Project, Configuration)], missing.TriedPaths);
    }

    [Fact]
    public void Missing_build_root_Reports_both_attempted_paths()
    {
        using var fixture = new LocatorFixture();
        var closure = fixture.CreateClosure();
        var binRoot = Path.Combine(fixture.Root, "missing-bin");
        Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable, binRoot);

        var missing = TestBuildOutputLocator.Locate(Project, Configuration, closure);

        Assert.Null(missing.Directory);
        Assert.Equal([Path.Combine(fixture.Root, Project, Configuration),
            Path.Combine(binRoot, Project, Configuration)], missing.TriedPaths);
    }

    [Fact]
    public void In_place_layout_Resolves_sibling_without_build_root()
    {
        using var fixture = new LocatorFixture();
        var testDirectory = Directory.CreateDirectory(Path.Combine(fixture.Root, "bin",
            "Mcg.AgentOrchestrator.Infrastructure.Tests", Configuration)).FullName;
        var output = fixture.CreateOutput("bin");

        var found = TestBuildOutputLocator.Locate(Project, Configuration, testDirectory);

        Assert.Equal(output, found.Directory);
        Assert.Equal([output], found.TriedPaths);
    }

    [Fact]
    public void Existing_sibling_Takes_precedence_over_build_root()
    {
        using var fixture = new LocatorFixture();
        var closure = fixture.CreateClosure();
        var sibling = fixture.CreateOutput("");
        fixture.CreateOutput("bin");
        Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable,
            Path.Combine(fixture.Root, "bin"));

        var found = TestBuildOutputLocator.Locate(Project, Configuration, closure);

        Assert.Equal(sibling, found.Directory);
        Assert.Equal([sibling], found.TriedPaths);
    }

    [Fact]
    public void Missing_test_assembly_Does_not_consult_build_root()
    {
        using var fixture = new LocatorFixture();
        var closure = fixture.CreateClosure(includeAssembly: false);
        fixture.CreateOutput("bin");
        Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable,
            Path.Combine(fixture.Root, "bin"));

        var missing = TestBuildOutputLocator.Locate(Project, Configuration, closure);

        Assert.Null(missing.Directory);
        Assert.Equal([Path.Combine(fixture.Root, Project, Configuration)], missing.TriedPaths);
    }

    [Fact]
    public void Sibling_missing_required_file_Continues_to_build_root()
    {
        using var fixture = new LocatorFixture();
        var closure = fixture.CreateClosure();
        var sibling = fixture.CreateOutput("");
        var output = fixture.CreateOutput("bin");
        File.WriteAllText(Path.Combine(output, "probe.dll"), "probe");
        Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable,
            Path.Combine(fixture.Root, "bin"));

        var found = TestBuildOutputLocator.Locate(Project, Configuration, closure, "probe.dll");

        Assert.Equal(output, found.Directory);
        Assert.Equal([sibling, output], found.TriedPaths);
    }

    [Fact]
    public void FixtureProbe_CopiedClosureFindsDllInExportedBuildRoot()
    {
        using var fixture = new LocatorFixture();
        var output = fixture.CreateOutput("bin");
        File.WriteAllText(Path.Combine(output, Project + ".dll"), "probe");
        Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable,
            Path.Combine(fixture.Root, "bin"));

        fixture.WithClosure((closure, configuration) =>
            Assert.Equal(output, FixtureProbeLocator.FindDirectory(closure, configuration, Project, Project + ".dll")));
    }

    [Fact]
    public void FixtureProbe_CopiedClosureFindsCompleteOutputInExportedBuildRoot()
    {
        using var fixture = new LocatorFixture();
        var output = fixture.CreateOutput("bin");
        string[] requiredFiles = [Project + ".dll", Project + ".exe",
            Project + ".deps.json", Project + ".runtimeconfig.json"];
        foreach (var name in requiredFiles)
            File.WriteAllText(Path.Combine(output, name), "probe");
        Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable,
            Path.Combine(fixture.Root, "bin"));

        fixture.WithClosure((closure, configuration) =>
            Assert.Equal(output, FixtureProbeLocator.FindDirectory(closure, configuration, Project, requiredFiles)));
    }

    [Fact]
    public void FixtureProbe_UnsetBuildRootReportsOnlySiblingPath()
    {
        using var fixture = new LocatorFixture();
        var output = fixture.CreateOutput("bin");
        File.WriteAllText(Path.Combine(output, Project + ".dll"), "probe");

        fixture.WithClosure((closure, configuration) =>
        {
            Assert.Null(FixtureProbeLocator.FindDirectory(closure, configuration, Project, Project + ".dll"));
            Assert.Equal([Path.Combine(fixture.Root, "summary", Project, Configuration)],
                FixtureProbeLocator.TriedPaths(closure, configuration, Project, Project + ".dll"));
        });
    }

    [Fact]
    public void FixtureProbe_IncompleteOutputIsRejectedEvenWhenDllExists()
    {
        using var fixture = new LocatorFixture();
        var output = fixture.CreateOutput("bin");
        string[] requiredFiles = [Project + ".dll", Project + ".exe",
            Project + ".deps.json", Project + ".runtimeconfig.json"];
        foreach (var name in requiredFiles.Take(3))
            File.WriteAllText(Path.Combine(output, name), "probe");
        Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable,
            Path.Combine(fixture.Root, "bin"));
        Assert.True(File.Exists(Path.Combine(output, requiredFiles[0])));
        Assert.False(File.Exists(Path.Combine(output, requiredFiles[3])));

        fixture.WithClosure((closure, configuration) =>
        {
            Assert.Null(FixtureProbeLocator.FindDirectory(closure, configuration, Project, requiredFiles));
            Assert.Equal([Path.Combine(fixture.Root, "summary", Project, Configuration), output],
                FixtureProbeLocator.TriedPaths(closure, configuration, Project, requiredFiles));
        });
    }

    [Fact]
    public void FixtureProbe_CompleteSiblingOutputRetainsPrecedence()
    {
        using var fixture = new LocatorFixture();
        var sibling = fixture.CreateOutput("summary");
        string[] requiredFiles = [Project + ".dll", Project + ".exe",
            Project + ".deps.json", Project + ".runtimeconfig.json"];
        foreach (var name in requiredFiles)
            File.WriteAllText(Path.Combine(sibling, name), "probe");
        fixture.CreateOutput("bin");
        Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable,
            Path.Combine(fixture.Root, "bin"));

        fixture.WithClosure((closure, configuration) =>
        {
            Assert.Equal(sibling, FixtureProbeLocator.FindDirectory(closure, configuration, Project, requiredFiles));
            Assert.Equal([sibling], FixtureProbeLocator.TriedPaths(closure, configuration, Project, requiredFiles));
        });
    }

    private const string SupervisorProbe = "Mcg.AgentOrchestrator.SupervisorLaunchProbe";

    [Fact]
    public void SupervisorProbe_ExactCurrentClosureWinsOverOtherBuildOutput()
    {
        using var fixture = new LocatorFixture();
        var otherOutput = Directory.CreateDirectory(Path.Combine(fixture.Root, "bin", SupervisorProbe, Configuration)).FullName;
        foreach (var suffix in new[] { ".dll", ".runtimeconfig.json" })
            File.WriteAllText(Path.Combine(otherOutput, SupervisorProbe + suffix), "other build");
        Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable, Path.Combine(fixture.Root, "bin"));

        fixture.WithClosure((closure, configuration) =>
        {
            foreach (var suffix in new[] { ".dll", ".runtimeconfig.json" })
                File.WriteAllText(Path.Combine(closure, SupervisorProbe + suffix), "current build");

            var found = Mcg.AgentOrchestrator.Infrastructure.Tests.DispatchProcessHostTestsConductorSupervisorWindowsLaunchAuthority.LocateProbe(closure, configuration);
            Assert.Equal(closure, found.Directory);
            Assert.Equal([closure], found.TriedPaths);
        });
    }

    [Theory]
    [InlineData(".dll")]
    [InlineData(".runtimeconfig.json")]
    public void SupervisorProbe_IncompleteCurrentClosureUsesCompleteExportedBuildOutput(string presentSuffix)
    {
        using var fixture = new LocatorFixture();
        var buildRoot = Path.Combine(fixture.Root, "bin");
        var output = Directory.CreateDirectory(Path.Combine(buildRoot, SupervisorProbe, Configuration)).FullName;
        foreach (var suffix in new[] { ".dll", ".runtimeconfig.json" })
            File.WriteAllText(Path.Combine(output, SupervisorProbe + suffix), "bound build");
        Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable, buildRoot);

        fixture.WithClosure((closure, configuration) =>
        {
            File.WriteAllText(Path.Combine(closure, SupervisorProbe + presentSuffix), "partial current build");

            var found = Mcg.AgentOrchestrator.Infrastructure.Tests.DispatchProcessHostTestsConductorSupervisorWindowsLaunchAuthority.LocateProbe(closure, configuration);
            Assert.Equal(output, found.Directory);
            Assert.Equal([closure, Path.Combine(fixture.Root, "summary", SupervisorProbe, Configuration), output], found.TriedPaths);
        });
    }

    [Theory]
    [InlineData(".dll")]
    [InlineData(".runtimeconfig.json")]
    public void SupervisorProbe_IncompleteCurrentClosureUsesCompleteSibling(string presentSuffix)
    {
        using var fixture = new LocatorFixture();
        var sibling = Directory.CreateDirectory(Path.Combine(fixture.Root, "summary", SupervisorProbe, Configuration)).FullName;
        foreach (var suffix in new[] { ".dll", ".runtimeconfig.json" })
            File.WriteAllText(Path.Combine(sibling, SupervisorProbe + suffix), "bound build");

        fixture.WithClosure((closure, configuration) =>
        {
            File.WriteAllText(Path.Combine(closure, SupervisorProbe + presentSuffix), "partial copy");

            var found = Mcg.AgentOrchestrator.Infrastructure.Tests.DispatchProcessHostTestsConductorSupervisorWindowsLaunchAuthority.LocateProbe(closure, configuration);
            Assert.Equal(sibling, found.Directory);
            Assert.Equal([closure, sibling], found.TriedPaths);
        });
    }

    [Theory]
    [InlineData(".dll", ".runtimeconfig.json")]
    [InlineData(".runtimeconfig.json", ".dll")]
    public void SupervisorProbe_PartialDirectoriesAreNeverCombined(string localSuffix, string siblingSuffix)
    {
        using var fixture = new LocatorFixture();
        var sibling = Directory.CreateDirectory(Path.Combine(fixture.Root, "summary", SupervisorProbe, Configuration)).FullName;
        File.WriteAllText(Path.Combine(sibling, SupervisorProbe + siblingSuffix), "partial sibling");

        fixture.WithClosure((closure, configuration) =>
        {
            File.WriteAllText(Path.Combine(closure, SupervisorProbe + localSuffix), "partial copy");

            var found = Mcg.AgentOrchestrator.Infrastructure.Tests.DispatchProcessHostTestsConductorSupervisorWindowsLaunchAuthority.LocateProbe(closure, configuration);
            Assert.Null(found.Directory);
            Assert.Equal([closure, sibling], found.TriedPaths);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SupervisorProbe_AbsentLocalCopyUsesOnlyCompleteBoundFallbackAndReportsPaths(bool complete)
    {
        using var fixture = new LocatorFixture();
        var buildRoot = Path.Combine(fixture.Root, "bin");
        var fallback = Directory.CreateDirectory(Path.Combine(buildRoot, SupervisorProbe, Configuration)).FullName;
        File.WriteAllText(Path.Combine(fallback, SupervisorProbe + ".dll"), "bound build");
        if (complete)
            File.WriteAllText(Path.Combine(fallback, SupervisorProbe + ".runtimeconfig.json"), "bound build");
        Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable, buildRoot);

        fixture.WithClosure((closure, configuration) =>
        {
            var found = Mcg.AgentOrchestrator.Infrastructure.Tests.DispatchProcessHostTestsConductorSupervisorWindowsLaunchAuthority.LocateProbe(closure, configuration);
            Assert.Equal(complete ? fallback : null, found.Directory);
            Assert.Equal([closure, Path.Combine(fixture.Root, "summary", SupervisorProbe, Configuration), fallback], found.TriedPaths);
        });
    }

    private sealed class LocatorFixture : IDisposable
    {
        private readonly string? _original = Environment.GetEnvironmentVariable(
            TestBuildOutputLocator.BuildOutputRootVariable);
        internal string Root { get; } = Directory.CreateTempSubdirectory("mcg-output-locator-").FullName;

        internal LocatorFixture()
            => Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable, null);

        internal string CreateClosure(bool includeAssembly = true)
        {
            var closure = Directory.CreateDirectory(Path.Combine(Root, ".c", "closure-token")).FullName;
            if (includeAssembly)
                File.WriteAllText(Path.Combine(closure,
                    Path.GetFileName(typeof(TestBuildOutputLocator).Assembly.Location)), "test assembly");
            return closure;
        }

        internal string CreateOutput(string binRoot)
            => Directory.CreateDirectory(Path.Combine(Root, binRoot, Project, Configuration)).FullName;

        internal void WithClosure(Action<string, string> assertion)
        {
            var closure = Directory.CreateDirectory(Path.Combine(Root, "summary", ".c", "closure-token")).FullName;
            File.WriteAllText(Path.Combine(closure,
                Path.GetFileName(typeof(TestBuildOutputLocator).Assembly.Location)), "test assembly");
            assertion(closure, Configuration);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(TestBuildOutputLocator.BuildOutputRootVariable, _original);
            Directory.Delete(Root, recursive: true);
        }
    }
}
