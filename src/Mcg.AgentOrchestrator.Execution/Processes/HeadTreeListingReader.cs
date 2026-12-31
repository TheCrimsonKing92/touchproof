using System.Text;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class HeadTreeListingReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static string? TryRead(string root, string id, Func<string, string?> environment)
    {
        if (id.Length != 40 || !id.All(char.IsAsciiHexDigitLower)) return null;
        try
        {
            if (environment("GIT_CONFIG_PARAMETERS") is not null || environment("GIT_CONFIG_COUNT") is not null)
                return null;
            var common = Volatile.Read(ref WorktreeCleanTreeFastPath.CommonDirectoryLocator)?.Invoke(root, environment);
            if (string.IsNullOrEmpty(common)) return null;
            var git = Path.GetFullPath(".git", Path.GetFullPath(root));
            if (Directory.Exists(git) && !GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(git, "commondir")))
            {
                if (!GitRevisionReader.HasOrdinaryDirectoryPath(git) ||
                    !GitRefStoreReader.HasConclusiveWorkTreeConfig(Path.Combine(git, "config"),
                        out var length, worktreeConfigPath: Path.Combine(git, "config.worktree"),
                        policy: GitRefReadPolicy.LiteralRef) || length != id.Length)
                    return null;
            }

            var objects = new MergeTrainGitObjectReader(common);
            using var reader = new GoalBranchObjectReader(root, objects.Read);
            var listing = new StringBuilder();
            var pending = new Stack<(string Path, GoalBranchObjectReader.TreeEntry Entry)>();
            pending.Push(("", new("040000", id)));
            while (pending.TryPop(out var item))
            {
                var (path, entry) = item;
                if (path.Length != 0)
                {
                    var type = entry.Mode switch
                    {
                        "040000" => "tree",
                        "160000" => "commit",
                        "100644" or "100755" or "120000" => "blob",
                        _ => null
                    };
                    if (type is null) return null;
                    listing.Append(entry.Mode).Append(' ').Append(type).Append(' ').Append(entry.Id)
                        .Append('\t').Append(path).Append('\0');
                }
                // Git recognizes the empty tree even without a stored object.
                if (!entry.IsTree || entry.Id == "4b825dc642cb6eb9a060e54bf8d69288fbee4904") continue;
                var prefix = path.Length == 0 ? "" : path + "/";
                // Push in reverse Git order. Latin-1 keys preserve byte order, with trees sorted as name/.
                foreach (var (key, child) in reader.ReadTree(entry.Id).OrderByDescending(
                             pair => pair.Value.IsTree ? pair.Key + "/" : pair.Key, StringComparer.Ordinal))
                {
                    var childPath = prefix + StrictUtf8.GetString(Encoding.Latin1.GetBytes(key));
                    if (!WorktreeDirtyTreeHasher.ValidPath(childPath)) return null;
                    pending.Push((childPath, child));
                }
            }
            return listing.ToString();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }
}
