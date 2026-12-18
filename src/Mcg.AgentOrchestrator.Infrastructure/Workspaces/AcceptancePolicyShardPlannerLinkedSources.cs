using System.Xml.Linq;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Linked sources have compile consumers beyond their containing project.
internal static class AcceptancePolicyShardPlannerLinkedSources
{
    internal static IReadOnlyDictionary<string, string[]> Table { get; } = ReadLinks();

    internal static IEnumerable<string> Consumers(string path) =>
        Table.TryGetValue(path.Replace('\\', '/'), out var projects) ? projects : [];

    private static IReadOnlyDictionary<string, string[]> ReadLinks()
    {
        const string resourcePrefix = "TestProject/";
        var assembly = typeof(AcceptancePolicyShardPlannerLinkedSources).Assembly;
        var resources = assembly.GetManifestResourceNames().Where(name => name.StartsWith(resourcePrefix, StringComparison.Ordinal))
            .ToDictionary(name => "tests/" + name[resourcePrefix.Length..].Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);
        var root = Path.GetPathRoot(AppContext.BaseDirectory)!;
        var consumers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var project in DeclaredTestProjectInventory.Registered.Where(project => project.ExtractedInfrastructure))
        {
            if (!resources.TryGetValue(project.Path, out var resource))
                throw new InvalidDataException($"Embedded test project is missing: {project.Path}");
            using var stream = assembly.GetManifestResourceStream(resource)!;
            var directory = Path.GetDirectoryName(Path.GetFullPath(project.Path, root))!;
            foreach (var include in XDocument.Load(stream).Descendants("Compile").Attributes("Include"))
            {
                var source = Path.GetFullPath(include.Value.Replace('\\', '/'), directory);
                var relative = Path.GetRelativePath(directory, source).Replace('\\', '/');
                if (!relative.StartsWith("../", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
                    continue;
                var sourcePath = Path.GetRelativePath(root, source).Replace('\\', '/');
                if (!consumers.TryGetValue(sourcePath, out var projects))
                    consumers[sourcePath] = projects = [];
                projects.Add(project.Path);
            }
        }

        return consumers.ToDictionary(entry => entry.Key, entry => entry.Value.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            StringComparer.OrdinalIgnoreCase);
    }
}
