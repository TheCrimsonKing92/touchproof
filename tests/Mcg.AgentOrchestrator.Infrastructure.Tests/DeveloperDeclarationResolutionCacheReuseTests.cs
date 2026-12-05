using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: each test owns its filesystem fixture, counters and cache.
public sealed class DeveloperDeclarationResolutionCacheReuseTests
{
    [Fact]
    public void Resolve_UnchangedInputs_SkipsEnumerationAndManifestResolution()
    {
        using var fixture = new Fixture();
        fixture.WriteSource("Project.Tests", "AlphaTests");
        fixture.WriteManifest(Fixture.DeclaredManifest);

        var first = fixture.Resolve();
        Assert.Equal("declared-project", Assert.Single(first.Selections).TestProject);
        Assert.Equal(1, fixture.UncachedResolves);
        Assert.Equal(1, fixture.SourceEnumerations);

        var second = fixture.Resolve();

        Assert.Equal(1, fixture.UncachedResolves);
        Assert.Equal(1, fixture.SourceEnumerations);
        Assert.Equal(first.Selections.ToArray(), second.Selections.ToArray());
        Assert.Equal(first.NotRun.ToArray(), second.NotRun.ToArray());
    }

    internal sealed class Fixture : IDisposable
    {
        internal const string Declaration = "deferred - AlphaTests";
        internal const string Candidate = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        internal const string DeclaredManifest = """
            {"checks":[{"name":"declared-test","type":"junit-command","project":"declared-project",
              "command":"cargo","arguments":["nextest","run"],"reports":["junit.xml"]}]}
            """;
        internal static readonly DateTime OriginalWriteTime = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        internal string Root { get; } = ConductorDriverTests.CreateTempDirectory();
        internal DeveloperDeclarationResolutionCache Cache { get; }
        internal int UncachedResolves { get; private set; }
        internal int SourceEnumerations { get; private set; }

        internal Fixture()
        {
            Cache = new DeveloperDeclarationResolutionCache(
                (root, tests, home) =>
                {
                    UncachedResolves++;
                    return DeveloperDeferredTestSelections.Resolve(root, tests, home);
                },
                (root, visitDirectory) =>
                {
                    SourceEnumerations++;
                    return DeveloperDeferredTestSelections.EnumerateSourceFiles(root, visitDirectory);
                });
        }

        internal DeveloperDeferredTestSelection Resolve(string tests = Declaration, string candidate = Candidate) =>
            Cache.Resolve(Root, tests, null, candidate);

        internal string WriteSource(string projectName, string className, string? subdirectory = null)
        {
            var project = Path.Combine(Root, "tests", projectName);
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, projectName + ".csproj"), "<Project />");
            var directory = subdirectory is null ? project : Path.Combine(project, subdirectory);
            Directory.CreateDirectory(directory);
            var source = Path.Combine(directory, className + ".cs");
            File.WriteAllText(source, $"public class {className} {{ }}");
            File.SetLastWriteTimeUtc(source, OriginalWriteTime);
            return source;
        }

        internal string WriteManifest(string json)
        {
            var directory = Path.Combine(Root, "config");
            Directory.CreateDirectory(directory);
            var manifest = Path.Combine(directory, "acceptance-manifest.json");
            File.WriteAllText(manifest, json);
            File.SetLastWriteTimeUtc(manifest, OriginalWriteTime);
            return manifest;
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
