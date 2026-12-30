using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Core.GitRefStoreReader;
using static Mcg.AgentOrchestrator.Infrastructure.GitRevisionReader;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Positive evidence from ref files only. Uncertainty belongs to git, never to a cached id.
internal static class GitRefFileResolver
{
    internal static bool TryResolve(string directory, string revision, out string objectId)
        => TryResolve(directory, revision, out objectId, Environment.GetEnvironmentVariable);

    internal static bool TryResolve(string directory, string revision, out string objectId,
        Func<string, string?> environment, GitConfigProofRelaxation configRelaxation = default)
        => TryResolveCore(directory, revision, out objectId, environment, configRelaxation);

    internal static bool TryResolveFullReference(string directory, string revision, out string objectId,
        Func<string, string?> environment, GitConfigProofRelaxation configRelaxation = default)
    {
        objectId = string.Empty;
        return (revision == "HEAD" || IsFullReference(revision)) &&
            TryResolveCore(directory, revision, out objectId, environment, configRelaxation);
    }

    private static bool TryResolveCore(string directory, string revision, out string objectId,
        Func<string, string?> environment, GitConfigProofRelaxation configRelaxation = default)
    {
        objectId = string.Empty;
        try
        {
            if (HasRefEnvironmentOverride(environment)) return false;
            if (revision.EndsWith("^{commit}", StringComparison.Ordinal) ||
                revision.EndsWith("^{tree}", StringComparison.Ordinal))
                return TryResolveCommitExpression(directory, revision, environment, out objectId, configRelaxation);
            // Raw IDs occur in receipt/tree comparisons too. Reuse the same object, namespace
            // and replacement proofs as peeling; an arbitrary hex string is never evidence.
            if (GitRefStoreReader.IsBranchObjectId(revision))
            {
                if (TryResolveCommitExpression(directory, revision + "^{commit}", environment, out objectId, configRelaxation))
                    return true;
                if (TryResolveCommitExpression(directory, revision + "^{tree}", environment, out objectId, configRelaxation) &&
                    objectId == revision) return true;
                objectId = string.Empty;
                return false;
            }
            return TryLocateRefStore(directory, environment, out var gitDirectory, out var commonDirectory, configRelaxation: configRelaxation) &&
                GitRefStoreReader.TryResolve(gitDirectory, commonDirectory, revision, GitRefReadPolicy.GitParity,
                    () => TryLocateRefStore(directory, environment, out var finalGit, out var finalCommon, configRelaxation: configRelaxation) &&
                        finalGit == gitDirectory && finalCommon == commonDirectory, out objectId, configRelaxation);
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool TryReadSymbolicHead(string directory, Func<string, string?> environment,
        bool shortName, out string? name, GitConfigProofRelaxation configRelaxation = default)
    {
        name = null;
        return !HasRefEnvironmentOverride(environment) &&
            TryLocateRefStore(directory, environment, out var gitDirectory, out var commonDirectory, configRelaxation: configRelaxation) &&
            GitRefStoreReader.TryReadSymbolicHead(gitDirectory, commonDirectory, shortName, out name, configRelaxation);
    }

    internal static bool TryConfirmUnbornHead(string directory, Func<string, string?> environment, GitConfigProofRelaxation configRelaxation = default) =>
        !HasRefEnvironmentOverride(environment) &&
        TryLocateRefStore(directory, environment, out var gitDirectory, out var commonDirectory, configRelaxation: configRelaxation) &&
        GitRefStoreReader.TryConfirmUnbornHead(gitDirectory, commonDirectory, configRelaxation);

    private static bool HasRefEnvironmentOverride(Func<string, string?> environment) =>
        GitPathQuery.RefusingEnvironmentVariables.Any(name => environment(name) is not null) ||
        environment("GIT_REPLACE_REF_BASE") is not null || environment("GIT_NO_REPLACE_OBJECTS") is not null;

    // Peel verified loose or packed objects. Tags, replacements and ambiguous
    // shorthand stay with Git; no object or ref value is cached across invocations.
    private static bool TryResolveCommitExpression(string directory, string revision,
        Func<string, string?> environment, out string objectId, GitConfigProofRelaxation configRelaxation = default)
    {
        objectId = string.Empty;
        var tree = revision.EndsWith("^{tree}", StringComparison.Ordinal);
        var basis = revision[..^(tree ? 7 : 9)];
        if (basis.IndexOfAny(['^', '~', ':', '@']) >= 0) return false;
        if (!TryLocateRefStore(directory, environment, out var gitDirectory, out var commonDirectory, configRelaxation: configRelaxation) ||
            !GitRefStoreReader.HasConclusiveWorkTreeConfig(Path.Combine(commonDirectory, "config"), out var idLength, configRelaxation: configRelaxation)) return false;
        if (WorkTreeMetadataEntryExists(Path.Combine(commonDirectory, "info", "grafts")) ||
            !TryReadSupportedRefs(commonDirectory, idLength, out var packed)) return false;

        string commit;
        if (ValidId(basis, idLength))
        {
            if (!AlternativesAbsent(gitDirectory, commonDirectory, packed, basis, includeBranch: true)) return false;
            commit = basis;
        }
        else
        {
            // A raw ID outside this repository's canonical format belongs to Git.
            // Sending it back through TryResolve would peel the same ID recursively.
            if (GitRefStoreReader.IsBranchObjectId(basis)) return false;
            if (!TryResolve(directory, basis, out commit, environment, configRelaxation)) return false;
        }
        // A tree is already peeled. Git accepts <tree-id>^{tree}, which is common when
        // validating stored train receipts. Never reinterpret a tree as a commit.
        if (tree && TryReadPeelObject(commonDirectory, commit, "tree", out _))
        {
            objectId = commit;
            return true;
        }
        if (!TryReadPeelObject(commonDirectory, commit, "commit", out var contents)) return false;
        // A valid commit begins with its tree. Do not interpret any other revision syntax.
        var lineEnd = Array.IndexOf(contents, (byte)'\n');
        if (lineEnd != 5 + idLength || !contents.AsSpan(0, 5).SequenceEqual("tree "u8)) return false;
        var treeId = Encoding.ASCII.GetString(contents, 5, idLength);
        if (!ValidId(treeId, idLength) || !HasOrdinaryCommitHeaders(contents.AsSpan(lineEnd + 1), idLength)) return false;
        if (!tree) { objectId = commit; return true; }
        if (!TryReadPeelObject(commonDirectory, treeId, "tree", out _)) return false;
        objectId = treeId;
        return true;
    }

    private static bool HasOrdinaryCommitHeaders(ReadOnlySpan<byte> headers, int idLength)
    {
        while (headers.StartsWith("parent "u8))
        {
            var end = headers.IndexOf((byte)'\n');
            if (end != 7 + idLength || !ValidId(Encoding.ASCII.GetString(headers[7..end]), idLength)) return false;
            headers = headers[(end + 1)..];
        }
        var authorEnd = headers.IndexOf((byte)'\n');
        if (authorEnd < 0 || !headers.StartsWith("author "u8)) return false;
        headers = headers[(authorEnd + 1)..];
        return headers.StartsWith("committer "u8) && headers.IndexOf("\n\n"u8) >= 0;
    }

    private static bool TryReadPeelObject(string commonDirectory, string id, string type, out byte[] contents)
    {
        var objects = Path.Combine(commonDirectory, "objects");
        if (id.Length != 40 || File.Exists(Path.Combine(objects, id[..2], id[2..])))
            return TryReadLooseObjectInStore(objects, id, type, 1_048_576, out contents);

        try
        {
            contents = new GitObjectStoreReader(commonDirectory).Read(id, type);
            return true;
        }
        catch (InvalidDataException)
        {
            // A packed commit fails the initial tree probe. Let the caller try it as a commit.
            contents = [];
            return false;
        }
    }

    internal static bool TryReadLooseObjectInStore(string objectsDirectory, string id, string type, int maximumBytes, out byte[] contents)
    {
        contents = [];
        var path = Path.Combine(objectsDirectory, id[..2], id[2..]);
        if (!HasOrdinaryDirectoryPath(Path.GetDirectoryName(path)!) ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
        using var file = File.OpenRead(path);
        // Bound both allocations and decompression work.
        if (file.Length > maximumBytes) return false;
        using var compressed = new ZLibStream(file, CompressionMode.Decompress);
        using var expanded = new MemoryStream();
        Span<byte> buffer = stackalloc byte[4096];
        int read;
        while ((read = compressed.Read(buffer)) != 0)
        {
            if (expanded.Length + read > maximumBytes) return false;
            expanded.Write(buffer[..read]);
        }
        var bytes = expanded.ToArray();
        var count = bytes.Length;
        var headerEnd = Array.IndexOf(bytes, (byte)0, 0, count);
        if (headerEnd < 0) return false;
        var expectedHeader = Encoding.ASCII.GetBytes(type + " " +
            (count - headerEnd - 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!bytes.AsSpan(0, headerEnd).SequenceEqual(expectedHeader)) return false;
        var hash = id.Length == 40 ? SHA1.HashData(bytes.AsSpan(0, count)) : SHA256.HashData(bytes.AsSpan(0, count));
        if (!Convert.ToHexString(hash).Equals(id, StringComparison.OrdinalIgnoreCase)) return false;
        contents = bytes[(headerEnd + 1)..count];
        return true;
    }
}
