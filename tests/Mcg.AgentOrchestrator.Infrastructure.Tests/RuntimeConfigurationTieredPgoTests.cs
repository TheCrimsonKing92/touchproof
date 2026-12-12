using System.Text.Json;
using System.Xml.Linq;
using Xunit;

// Parallel-safe: reads the candidate manifest and project files, plus the App runtimeconfig beside the test assembly.
[LiveTreeStructural]
public sealed class RuntimeConfigurationTieredPgoTests
{
    private const string AppProject = "Mcg.AgentOrchestrator.App";

    [Fact]
    public void AppRuntimeConfig_DisablesTieredPgo() =>
        TieredPgoRuntimeConfigurationTests.AssertFalseProperties(
            AppProject, TieredPgoRuntimeConfigurationTests.TieredPgoProperty);

    [Fact]
    public void AppRuntimeConfig_ExistingGcSettings_AreUnchanged() =>
        TieredPgoRuntimeConfigurationTests.AssertFalseProperties(
            AppProject, "System.GC.Server", "System.GC.Concurrent");

    [Theory]
    [MemberData(nameof(ManifestTestProjects))]
    public void ManifestTestProject_QualifiesForSharedTieredPgoCheck(string project)
    {
        var root = VerifiedRepositoryRoot.Find();
        var path = Path.GetFullPath(project, root);
        var relativePath = Path.GetRelativePath(root, path).Replace('\\', '/');
        Assert.True(relativePath.StartsWith("tests/", StringComparison.Ordinal),
            $"{project}: the shared TieredPGO check requires the project to be under tests/.");

        var properties = XDocument.Load(path).Root!.Elements("PropertyGroup").Elements("IsTestProject");
        Assert.True(properties.Any(property => string.Equals(property.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase)),
            $"{project}: the shared TieredPGO check requires IsTestProject=true.");
    }

    public static IEnumerable<object[]> ManifestTestProjects()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(VerifiedRepositoryRoot.Find(), "config", "acceptance-manifest.json")));
        var projects = manifest.RootElement.GetProperty("checks").EnumerateArray()
            .Where(check => check.GetProperty("type").GetString() == "dotnet-test")
            .Select(check => check.GetProperty("project").GetString()!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Assert.NotEmpty(projects);

        foreach (var project in projects)
            yield return [project];
    }
}
