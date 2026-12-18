using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

public sealed class DeclaredTestProjectCatalogGuardTests
{
    [Fact]
    public void RepositoryTestProjectsAreRegisteredAndGateProjectsAreRunnable()
    {
        var root = VerifiedRepositoryRoot.Find();
        var catalog = DeclaredTestProjectCatalog.Default;
        Assert.Empty(catalog.FindUnregistered(root));

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "config", "acceptance-manifest.json")));
        var checks = manifest.RootElement.GetProperty("checks").EnumerateArray()
            .Where(check => check.GetProperty("type").GetString() == "dotnet-test")
            .Select(check => check.GetProperty("project").GetString()).ToArray();
        foreach (var project in catalog.Projects)
        {
            Assert.True(File.Exists(Path.Combine(root, project.Path)), $"Registered project is missing: {project.Path}");
            Assert.Contains(project.Path, checks);
        }
    }

    [Fact]
    public void ReportsTheUnregisteredProjectAndSkipsHelpersAndGeneratedOutputs()
    {
        var root = Directory.CreateTempSubdirectory("mcg-test-catalog-");
        const string unregistered = "tests/Unknown/Mcg.Unknown.csproj";
        const string testProject = "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>";
        try
        {
            Write("tests/Support/Helper.csproj", "<Project />");
            Write("tests/Unknown/obj/Fake.Tests.csproj", testProject);
            Write("tests/Unknown/Bin/Fake.Tests.csproj", testProject);
            Assert.Empty(DeclaredTestProjectCatalog.Default.FindUnregistered(root.FullName));

            Write(unregistered, testProject);
            Assert.Equal(unregistered, Assert.Single(DeclaredTestProjectCatalog.Default.FindUnregistered(root.FullName)));
        }
        finally
        {
            root.Delete(recursive: true);
        }

        void Write(string relativePath, string content)
        {
            var path = Path.Combine(root.FullName, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
    }
}
