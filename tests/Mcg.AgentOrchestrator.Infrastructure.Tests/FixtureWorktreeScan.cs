internal sealed class FixtureWorktreeScan
{
    internal readonly HashSet<string> Files = new(StringComparer.Ordinal);
    internal readonly HashSet<string> Directories = new(StringComparer.Ordinal);
    internal readonly HashSet<string> Ignored = new(StringComparer.Ordinal);
    internal readonly HashSet<string> TrackedDirectories = new(StringComparer.Ordinal);
    internal bool HasIgnoreFiles { get; private set; }

    internal static bool TryScan(FixtureRepositoryWriter writer, Dictionary<string, string> staged,
        bool ignoreCase, out FixtureWorktreeScan scan)
    {
        scan = new FixtureWorktreeScan();
        var rules = new FixtureIgnoreRules(ignoreCase);
        if (!rules.Push(Path.Combine(writer.CommonDirectory, "info", "exclude"), "")) return false;
        scan.HasIgnoreFiles = rules.Count > 0;

        var spellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in staged.Keys)
        {
            if (!InProcessGitFunnel.SafeFixturePath(path) || InProcessGitFunnel.IsAttributesFile(path)) return false;
            for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
            {
                var directory = path[..slash];
                if (staged.ContainsKey(directory) || !MatchSpelling(spellings, directory)) return false;
                scan.TrackedDirectories.Add(directory);
            }
            if (!MatchSpelling(spellings, path)) return false;
        }
        return scan.Visit(writer.Root, "", rules, spellings, staged);
    }

    private bool Visit(string directory, string relativeDirectory, FixtureIgnoreRules rules,
        Dictionary<string, string> spellings, Dictionary<string, string> staged)
    {
        var inheritedRuleCount = rules.Count;
        var ignoreFile = Path.Combine(directory, ".gitignore");
        HasIgnoreFiles |= Path.Exists(ignoreFile);
        if (!rules.Push(ignoreFile, relativeDirectory)) return false;
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            var name = Path.GetFileName(path);
            if (relativeDirectory.Length == 0 && name == ".git") continue;
            var relative = relativeDirectory.Length == 0 ? name : relativeDirectory + "/" + name;
            var attributes = File.GetAttributes(path);
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            if (name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                InProcessGitFunnel.IsAttributesFile(relative) ||
                name.Any(c => c > 127) ||
                !MatchSpelling(spellings, relative) ||
                (isDirectory ? staged.ContainsKey(relative) : TrackedDirectories.Contains(relative))) return false;

            if (!staged.ContainsKey(relative) && rules.IsIgnored(relative, isDirectory))
            {
                Ignored.Add(relative);
                continue;
            }
            if (!InProcessGitFunnel.SafeFixturePath(relative) || (attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            if (isDirectory)
            {
                Directories.Add(relative);
                if (!Visit(path, relative, rules, spellings, staged)) return false;
            }
            else Files.Add(relative);
        }
        rules.PopTo(inheritedRuleCount);
        return true;
    }

    private static bool MatchSpelling(Dictionary<string, string> spellings, string path) =>
        spellings.TryAdd(path, path) || spellings[path] == path;

    internal static bool TryReadTracked(FixtureRepositoryWriter writer, IEnumerable<string> paths,
        out Dictionary<string, byte[]> content)
    {
        content = new(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (!InProcessGitFunnel.SafeFixturePath(path) || InProcessGitFunnel.IsAttributesFile(path) ||
                InProcessGitFunnel.HasWorkingAttributes(writer, path)) return false;
            // An absent ancestor is a deletion. A reparse point or a directory/file replacement
            // needs git's type-change handling, even when the original leaf is no longer present.
            var absolute = writer.Root;
            var parts = path.Split('/');
            for (var i = 0; i < parts.Length; i++)
            {
                absolute = Path.Combine(absolute, parts[i]);
                if (!Path.Exists(absolute)) break;
                var attributes = File.GetAttributes(absolute);
                var isLeaf = i == parts.Length - 1;
                if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                    ((attributes & FileAttributes.Directory) != 0) == isLeaf) return false;
                if (isLeaf) content.Add(path, File.ReadAllBytes(absolute));
            }
        }
        return true;
    }

    internal string[] Untracked(Dictionary<string, string> staged) => Files.Where(path => !staged.ContainsKey(path))
        .Select(path =>
        {
            for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
                if (!TrackedDirectories.Contains(path[..slash])) return path[..(slash + 1)];
            return path;
        })
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
}
