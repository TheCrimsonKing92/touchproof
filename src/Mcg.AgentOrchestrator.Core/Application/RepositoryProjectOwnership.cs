namespace Mcg.AgentOrchestrator.Core;

internal static class RepositoryProjectOwnership
{
    internal const string InfrastructureTestsRoot = DeclaredTestProjectCatalog.InfrastructureRoot;

    internal static string? FindNestedProjectFile(string repositoryRoot, string projectDirectory, string sourcePath)
    {
        try
        {
            repositoryRoot = Path.GetFullPath(repositoryRoot);
            var projectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory, repositoryRoot));
            var source = Path.GetFullPath(sourcePath, repositoryRoot);
            var projectPrefix = Path.EndsInDirectorySeparator(projectRoot)
                ? projectRoot : projectRoot + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!source.StartsWith(projectPrefix, comparison))
                return null;

            for (var directory = Path.GetDirectoryName(source);
                directory is not null && !directory.Equals(projectRoot, comparison);
                directory = Path.GetDirectoryName(directory))
            {
                if (!Directory.Exists(directory))
                    continue;

                var project = Directory.EnumerateFiles(directory, "*.csproj")
                    .Order(StringComparer.Ordinal).FirstOrDefault();
                if (project is not null)
                    return Path.GetRelativePath(repositoryRoot, project).Replace('\\', '/');
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // An unavailable filesystem observation cannot establish a nested owner.
        }

        return null;
    }

    internal static Dictionary<string, string?> CreateProjectFileMemo() =>
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static IEnumerable<string> DefaultListProjectFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*.csproj");

    internal static string? FindNestedProjectFile(
        string repositoryRoot,
        string projectDirectory,
        string sourcePath,
        IDictionary<string, string?> projectFileByDirectory,
        Func<string, IEnumerable<string>>? listProjectFiles = null)
    {
        try
        {
            repositoryRoot = Path.GetFullPath(repositoryRoot);
            var projectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory, repositoryRoot));
            var source = Path.GetFullPath(sourcePath, repositoryRoot);
            var projectPrefix = Path.EndsInDirectorySeparator(projectRoot)
                ? projectRoot : projectRoot + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!source.StartsWith(projectPrefix, comparison))
                return null;

            for (var directory = Path.GetDirectoryName(source);
                directory is not null && !directory.Equals(projectRoot, comparison);
                directory = Path.GetDirectoryName(directory))
            {
                if (!projectFileByDirectory.TryGetValue(directory, out var project))
                {
                    project = Directory.Exists(directory)
                        ? (listProjectFiles ?? DefaultListProjectFiles)(directory).Order(StringComparer.Ordinal).FirstOrDefault()
                        : null;
                    projectFileByDirectory[directory] = project;
                }

                if (project is not null)
                    return Path.GetRelativePath(repositoryRoot, project).Replace('\\', '/');
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Leave failed listings uncached so the next lookup can retry.
        }

        return null;
    }

    internal static bool IsExtractedInfrastructureProject(string? project)
    {
        if (DeclaredTestProjectCatalog.Default.FindProject(project) is { } entry)
            return entry.ExtractedInfrastructure;
        if (string.IsNullOrWhiteSpace(project))
            return false;

        // Manifests can declare extracted projects outside the repository catalog.
        var normalized = project.Replace('\\', '/').Trim();
        var fileName = Path.GetFileName(normalized);
        return normalized.Contains(InfrastructureTestsRoot, StringComparison.OrdinalIgnoreCase) &&
            !normalized.EndsWith(DeclaredTestProjectCatalog.InfrastructurePath, StringComparison.OrdinalIgnoreCase) &&
            fileName.StartsWith("Mcg.AgentOrchestrator.Infrastructure.", StringComparison.OrdinalIgnoreCase) &&
            fileName.EndsWith(".Tests.csproj", StringComparison.OrdinalIgnoreCase);
    }
}
