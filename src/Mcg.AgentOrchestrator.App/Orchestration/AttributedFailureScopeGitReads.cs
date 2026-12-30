using System.Text;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class AttributedFailureScopeGitReads(string root)
{
    internal static readonly AsyncLocal<bool> ForceUnavailable = new();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private GitObjectBatchSession? _batch;
    private bool _batchClosed;
    private MergeTrainGitObjectReader? _objects;

    private GoalBranchObjectReader OpenReader()
    {
        if (_objects is null)
        {
            if (!GitRevisionReader.TryLocateRefStore(root, Environment.GetEnvironmentVariable, out _, out var common))
                throw new NotSupportedException();
            _objects = new(common);
        }
        return new(root, _objects.Read);
    }

    internal string? MergeBase(string revision)
    {
        try
        {
            if (ForceUnavailable.Value || !GitRefFileResolver.TryResolveFullReference(root,
                $"refs/heads/{TrunkBranchName.Default}", out var trunk, Environment.GetEnvironmentVariable))
                return null;
            using var reader = OpenReader();
            var result = reader.FindUniqueMergeBase(trunk, revision);
            return reader.HasShallowHistory ? null : result;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal HashSet<string>? ChangedSourcePaths(string baseline, string revision)
    {
        if (ForceUnavailable.Value) return null;
        try
        {
            using var reader = OpenReader();
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in GoalBranchTreeContentDetector.DiffTrees(reader,
                reader.ReadCommitTree(baseline), reader.ReadCommitTree(revision)))
            {
                if (!entry.Path.StartsWith("src/", StringComparison.Ordinal)) continue;
                if (!IsPlainPath(entry.Path) || !RegularOrAbsent(entry.OldMode) || !RegularOrAbsent(entry.NewMode))
                    return null;
                paths.Add(entry.Path);
            }
            return paths;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal string? ReadBlob(string commit, string path)
    {
        if (ForceUnavailable.Value || !IsPlainPath(path)) return null;
        try
        {
            var parts = path.Split('/');
            // The caller evaluates paths separately and has no disposal hook. After the first
            // batch closes, later Line calls can still read committed objects directly.
            if (_batchClosed)
            {
                using var reader = OpenReader();
                var tree = reader.ReadCommitTree(commit);
                foreach (var part in parts[..^1])
                {
                    if (!reader.ReadTree(tree).TryGetValue(part, out var child) || !child.IsTree) return null;
                    tree = child.Id;
                }
                if (!reader.ReadTree(tree).TryGetValue(parts[^1], out var file) || !Regular(file.Mode)) return null;
                return StrictUtf8.GetString(_objects!.Read(file.Id, "blob"));
            }

            _batch ??= new(root);
            var id = _batch.ReadCommit(commit).TreeId;
            foreach (var part in parts[..^1])
            {
                if (!_batch.ReadTree(id).TryGetValue(part, out var child) || !child.IsTree) return null;
                id = child.Id;
            }
            if (!_batch.ReadTree(id).TryGetValue(parts[^1], out var blob) || !Regular(blob.Mode)) return null;
            var bytes = _batch.ReadBlob(blob.Id);
            var text = _batch.DecodeBlob(bytes);
            return text == StrictUtf8.GetString(bytes) ? text : null;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            EndRead();
            return null;
        }
    }

    internal void EndRead()
    {
        if (_batch is null) return;
        _batchClosed = true;
        _batch.Dispose();
        _batch = null;
    }

    private static bool Regular(string mode) => mode is "100644" or "100755";
    private static bool RegularOrAbsent(string mode) => mode == "000000" || Regular(mode);
    private static bool IsPlainPath(string path) =>
        !path.StartsWith(' ') && !path.EndsWith(' ') &&
        !path.Any(character => character is < ' ' or > '~' or '"' or '\\');

    private static bool Unavailable(Exception ex) => ex is InvalidOperationException or IOException
        or InvalidDataException or UnauthorizedAccessException or NotSupportedException or ArgumentException;
}
