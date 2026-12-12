using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Owned by exactly one lookup, including its nested confirmation. Never retained by a reader.
internal sealed class GitLookupDirectoryProbe
{
    private readonly HashSet<string> ordinaryDirectories = new(StringComparer.Ordinal);

    // Counts attempted directory metadata queries; cached DirectoryInfo attributes need no second query.
    internal int Reads { get; private set; }

    internal bool HasOrdinaryDirectoryPath(string directory)
    {
        var walked = new List<string>();
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
        {
            var key = Path.TrimEndingDirectorySeparator(current.FullName);
            if (ordinaryDirectories.Contains(key)) break;
            Reads++;
            if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0 ||
                current.Name != current.Name.TrimEnd(' ', '.') ||
                OperatingSystem.IsWindows() && current.Name.Contains('~')) return false;
            walked.Add(key);
        }
        // Remember only chains whose entire ancestry passed, including when joining a known chain.
        ordinaryDirectories.UnionWith(walked);
        return true;
    }

    internal static bool EntryExists(string path) => GitRefStoreReader.EntryExists(path);
}
