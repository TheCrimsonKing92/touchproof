using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Core.GitRefStoreReader;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Admission observes literal branch IDs through ordinary user, remote and commit
// settings. Git-backed derivation owns revision and object validation.
internal static class AdmissionFactsRefReader
{
    internal static bool TryResolve(string directory, string revision, out string objectId,
        Func<string, string?>? environment = null)
    {
        objectId = string.Empty;
        environment ??= Environment.GetEnvironmentVariable;
        try
        {
            foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_NAMESPACE",
                "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_CONFIG", "GIT_CONFIG_COUNT" })
                if (environment(name) is not null) return false;
            var entry = Path.Combine(Path.GetFullPath(directory), ".git");
            return TryLocate(entry, directory, out var git, out var common) &&
                GitRefStoreReader.TryResolve(git, common, revision, GitRefReadPolicy.LiteralRef,
                    () => TryLocate(entry, directory, out var finalGit, out var finalCommon) &&
                        finalGit == git && finalCommon == common, out objectId);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool TryLocate(string entry, string directory, out string git, out string common)
    {
        git = common = string.Empty;
        if (!Ordinary(entry)) return false;
        var gitDirectory = Directory.Exists(entry) ? entry : ResolvePointer(entry, "gitdir: ", directory);
        if (gitDirectory is null || !OrdinaryDirectory(gitDirectory)) return false;
        var commonPath = Path.Combine(gitDirectory, "commondir");
        var commonDirectory = EntryExists(commonPath) ? ResolvePointer(commonPath, "", gitDirectory) : gitDirectory;
        if (commonDirectory is null || !OrdinaryDirectory(commonDirectory)) return false;
        git = gitDirectory;
        common = commonDirectory;
        return true;
    }

    private static string? ResolvePointer(string file, string prefix, string directory)
    {
        if (!Ordinary(file)) return null;
        var text = ReadBranchMetadataLine(file);
        return text is not null && text.StartsWith(prefix, StringComparison.Ordinal) && text.Length > prefix.Length
            ? Path.GetFullPath(text[prefix.Length..], directory) : null;
    }

    private static bool Ordinary(string path) => EntryExists(path) &&
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
    private static bool OrdinaryDirectory(string path)
    {
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
            if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }
}
