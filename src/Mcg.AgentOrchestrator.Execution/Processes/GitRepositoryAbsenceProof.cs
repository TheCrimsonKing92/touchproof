namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class GitRepositoryAbsenceProof
{
    internal static bool TryConfirmAbsent(string directory, Func<string, string?> environment)
    {
        try
        {
            if (GitPathQuery.RefusingEnvironmentVariables.Any(name => environment(name) is not null))
                return false;

            // Inspect the original segments before normalization can hide an alias.
            if (!Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal) ||
                directory.Split(['/', '\\']).Any(part => part == ".." ||
                    part.TrimEnd(' ', '.').Equals(".git", StringComparison.OrdinalIgnoreCase)) ||
                !Directory.Exists(directory))
                return false;

            var fullPath = Path.GetFullPath(directory);
            if (!new GitLookupDirectoryProbe().HasOrdinaryDirectoryPath(fullPath))
                return false;

            // Git can discover a worktree marker or a bare repository in any ancestor.
            for (var current = new DirectoryInfo(fullPath); current is not null; current = current.Parent)
            {
                if (GitLookupDirectoryProbe.EntryExists(Path.Combine(current.FullName, ".git")) ||
                    GitLookupDirectoryProbe.EntryExists(Path.Combine(current.FullName, "HEAD")))
                    return false;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
