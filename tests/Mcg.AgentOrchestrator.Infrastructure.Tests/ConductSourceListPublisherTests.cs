using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: registry, project roots and publication destination are test-owned.
public sealed class ConductSourceListPublisherTests
{
    [Fact]
    public void Publish_ListsHomeAndRegisteredProjects_AndRegistrySaveRewritesSnapshot()
    {
        var root = Directory.CreateTempSubdirectory("conduct-sources-").FullName;
        try
        {
            var home = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;
            Directory.CreateDirectory(Path.Combine(home, ".git"));
            var registryDirectory = Path.Combine(root, "registry");
            var data = Path.Combine(root, "data");
            var destination = Path.Combine(root, "conduct-sources.json");
            var seed = new OrchestratorProjectRegistry(registryDirectory, data);
            var alpha = Register(seed, "alpha");
            var beta = Register(seed, "beta");
            var registry = new OrchestratorProjectRegistry(registryDirectory, data)
            {
                ConductSourcesPath = destination,
                ConductSourcesHomeRoot = home
            };

            Assert.False(File.Exists(destination));
            registry.PublishConductSources();
            (string Label, string Path)[] initial =
            [
                ("home", Path.Combine(home, ".orchestrator", "logs", "conduct-events.log")),
                ("alpha", alpha),
                ("beta", beta)
            ];
            Assert.Equal(initial, ReadSources());

            var gamma = Register(registry, "gamma");
            Assert.Equal([.. initial, ("gamma", gamma)], ReadSources());
            Assert.Empty(Directory.EnumerateFiles(root, "conduct-sources.json.*.tmp"));

            string Register(OrchestratorProjectRegistry target, string name)
            {
                var project = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
                Directory.CreateDirectory(Path.Combine(project, ".git"));
                target.CreateProject(name, project);
                return OrchestratorWorkspace.ForProject(name, project, dataRootDirectory: data).ConductEventsLogPath;
            }

            (string Label, string Path)[] ReadSources()
            {
                using var document = JsonDocument.Parse(File.ReadAllText(destination));
                Assert.Equal(1, document.RootElement.GetProperty("schemaVersion").GetInt32());
                return document.RootElement.GetProperty("sources").EnumerateArray().Select(source =>
                {
                    var path = source.GetProperty("path").GetString()!;
                    Assert.True(Path.IsPathFullyQualified(path));
                    return (source.GetProperty("label").GetString()!, path);
                }).ToArray();
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
