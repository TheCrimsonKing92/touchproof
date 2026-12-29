using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using TreeEntry = Mcg.AgentOrchestrator.Infrastructure.GitObjectBatchSession.TreeEntry;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class SoloRepairTestSourceSnapshot : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly HashSet<string> written = new(StringComparer.Ordinal);
    internal string Root { get; } = Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("solo-repair-test-sources"),
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(Root)) RecursiveDirectoryRemoval.Delete(Root);
    }

    internal void Materialize(string repository, string revision)
    {
        Directory.CreateDirectory(Root);
        using var objects = new GitObjectBatchSession(repository);
        var step = "revision-unresolved";
        try
        {
            var commit = objects.ReadCommit(revision);
            if (!commit.Id.Equals(revision, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("revision-unverified");

            step = "manifest-lookup";
            string? manifest = null;
            foreach (var location in AcceptanceManifestLocator.SearchedLocations(Root))
            {
                var relative = Path.GetRelativePath(Root, location).Replace(Path.DirectorySeparatorChar, '/');
                CheckedPath(relative);
                if (Find(objects, commit.TreeId, relative) is not { IsTree: false } entry) continue;
                step = "manifest-read";
                Write(objects, relative, entry);
                manifest = location;
                break;
            }
            if (manifest is null) throw new InvalidDataException("manifest-unavailable");
            step = "manifest-invalid";
            ValidateRoots(manifest);
            foreach (var root in LaneTestSourceRootResolver.Resolve(Root))
            {
                step = "root-lookup";
                if (Find(objects, commit.TreeId, root) is not { IsTree: true } tree) continue;
                Directory.CreateDirectory(CheckedPath(root));
                step = "source-tree-or-blob-read";
                CopySources(objects, tree.Id, root, root.Split('/').Any(segment => segment is "bin" or "obj"));
            }
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or JsonException)
        {
            throw new InvalidDataException($"{step}: {error.Message}", error);
        }
    }

    private void ValidateRoots(string path)
    {
        // Detect escapes before engine validation turns them into generic manifest errors.
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (!document.RootElement.TryGetProperty("engine", out var engine) ||
            !engine.TryGetProperty("laneTestSourceRoots", out var roots)) return;

        foreach (var root in roots.EnumerateArray())
            if (root.GetString() is { Length: > 0 } value)
                CheckedPath(value.Replace('\\', '/'));
    }

    private string CheckedPath(string relative)
    {
        if (relative.StartsWith('/') || Path.IsPathRooted(relative) || relative.Contains(':') || relative.Split('/').Contains(".."))
            throw new InvalidDataException("snapshot-path-escape");
        var full = Path.GetFullPath(relative, Root);
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("snapshot-path-escape");
        return full;
    }

    private static TreeEntry? Find(GitObjectBatchSession objects, string tree, string path)
    {
        TreeEntry? entry = null;
        foreach (var segment in path.Split('/'))
        {
            if (entry is { IsTree: false }) return null;
            entry = Entries(objects, tree).SingleOrDefault(pair => pair.Name == segment).Entry;
            if (entry is null) return null;
            CheckMode(entry);
            tree = entry.Id;
        }
        return entry;
    }

    private static IEnumerable<(string Name, TreeEntry Entry)> Entries(GitObjectBatchSession objects, string tree)
    {
        foreach (var (key, entry) in objects.ReadTree(tree))
        {
            var name = StrictUtf8.GetString(Encoding.Latin1.GetBytes(key));
            if (name is "" or "." or ".." || name.IndexOfAny(['/', '\\', ':', '\0']) >= 0)
                throw new InvalidDataException("snapshot-path-escape");
            yield return (name, entry);
        }
    }

    private static void CheckMode(TreeEntry entry)
    {
        if (entry.Mode is "120000" or "160000")
            throw new InvalidDataException("snapshot-path-escape");
        if (!entry.IsTree && entry.Mode is not ("100644" or "100755"))
            throw new InvalidDataException("tree-invalid-mode");
    }

    private void CopySources(GitObjectBatchSession objects, string tree, string directory, bool excluded)
    {
        foreach (var (name, entry) in Entries(objects, tree))
        {
            CheckMode(entry);
            var path = directory + "/" + name;
            if (entry.IsTree)
                CopySources(objects, entry.Id, path, excluded || name is "bin" or "obj");
            else if (!excluded && name.EndsWith(".cs", OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                Write(objects, path, entry);
        }
    }

    private void Write(GitObjectBatchSession objects, string relative, TreeEntry entry)
    {
        var path = CheckedPath(relative);
        if (!written.Add(path)) return;
        var bytes = objects.ReadBlob(entry.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Open(path, FileMode.CreateNew, FileAccess.Write);
        file.Write(bytes);
    }
}
