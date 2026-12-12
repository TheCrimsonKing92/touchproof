using System.Text;

internal static class InProcessGitRefListingForms
{
    internal static bool TryRead(FixtureRepositoryWriter writer, out string output, out int exit)
    {
        output = "";
        exit = 1;
        var common = writer.CommonDirectory;
        if (writer.IsLinkedWorktree && Path.Exists(Path.Combine(writer.GitDirectory, "refs"))) return false;

        var directories = new Stack<string>();
        directories.Push(Path.Combine(common, "refs"));
        var refs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        while (directories.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var reference = Path.GetRelativePath(common, entry).Replace('\\', '/');
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                    reference.Split('/')[1] is "bisect" or "rewritten" or "worktree" ||
                    !FixtureRepositoryWriter.SafeFixturePath(reference)) return false;
                FixtureRepositoryWriter.ValidateRef(reference);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    directories.Push(entry);
                    continue;
                }

                var line = Encoding.ASCII.GetString(File.ReadAllBytes(entry));
                if (line.Length != 41 || line[^1] != '\n') return false;
                var id = line[..^1];
                if (!id.All(char.IsAsciiHexDigit)) return false;
                var objectPath = $"objects/{id[..2]}/{id[2..]}";
                if (!InProcessGitFunnel.SafeFileLocation(common, objectPath)) return false;
                // Fixture refs point to loose commits. Tags that point to other
                // object types and malformed or missing objects go to Git.
                writer.ReadObject(id, "commit");
                refs.Add(reference, id);
            }
        }

        output = string.Concat(refs.Select(pair => $"{pair.Value} {pair.Key}\n"));
        exit = refs.Count == 0 ? 1 : 0;
        return true;
    }
}
