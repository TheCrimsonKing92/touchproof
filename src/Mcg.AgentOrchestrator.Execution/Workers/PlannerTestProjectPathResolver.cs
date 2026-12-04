namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class PlannerTestProjectPathResolver
{
    internal static bool ExistsUnderTestProject(
        string workingDirectory,
        string citedPath,
        string rootCandidate,
        bool hasExplicitDirectory,
        Func<string, string?, bool> existsWithExactCasing)
    {
        if (!hasExplicitDirectory || Path.IsPathRooted(citedPath) || rootCandidate.IndexOfAny(['*', '?']) >= 0 ||
            citedPath.Split('/', '\\').Contains(".."))
        {
            return false;
        }

        var testsDirectory = Path.Combine(workingDirectory, "tests");
        if (!Directory.Exists(testsDirectory) || existsWithExactCasing(rootCandidate, workingDirectory))
        {
            return false;
        }

        var relativePath = citedPath.Replace('/', Path.DirectorySeparatorChar);
        try
        {
            foreach (var projectDirectory in Directory.EnumerateDirectories(testsDirectory))
            {
                var candidate = Path.Combine(projectDirectory, relativePath);
                if (File.Exists(candidate) && existsWithExactCasing(candidate, workingDirectory))
                {
                    return true;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }
}
