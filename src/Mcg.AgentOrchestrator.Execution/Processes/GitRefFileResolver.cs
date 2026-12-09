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
        Func<string, string?> environment)
        => TryResolveCore(directory, revision, out objectId, environment);

    internal static bool TryResolveFullReference(string directory, string revision, out string objectId,
        Func<string, string?> environment)
    {
        objectId = string.Empty;
        return (revision == "HEAD" || IsFullReference(revision)) &&
            TryResolveCore(directory, revision, out objectId, environment);
    }

    private static bool TryResolveCore(string directory, string revision, out string objectId,
        Func<string, string?> environment)
    {
        objectId = string.Empty;
        try
        {
            if (HasRefEnvironmentOverride(environment)) return false;
            if (revision.EndsWith("^{commit}", StringComparison.Ordinal) ||
                revision.EndsWith("^{tree}", StringComparison.Ordinal))
                return TryResolveCommitExpression(directory, revision, environment, out objectId);
            // Raw IDs occur in receipt/tree comparisons too. Reuse the same object, namespace
            // and replacement proofs as peeling; an arbitrary hex string is never evidence.
            if (IsBranchObjectId(revision))
            {
                if (TryResolveCommitExpression(directory, revision + "^{commit}", environment, out objectId))
                    return true;
                if (TryResolveCommitExpression(directory, revision + "^{tree}", environment, out objectId) &&
                    objectId == revision) return true;
                objectId = string.Empty;
                return false;
            }
            if (!TryLocateRefStore(directory, environment, out var gitDirectory, out var commonDirectory) ||
                !HasConclusiveWorkTreeConfig(Path.Combine(commonDirectory, "config"), out var idLength) ||
                !TryReadSupportedRefs(commonDirectory, idLength, out var packed)) return false;
            var fullReference = revision == "HEAD" || IsFullReference(revision);
            if (fullReference && !AlternativesAbsent(gitDirectory, commonDirectory, packed, revision,
                includeBranch: true, includeExact: false)) return false;
            var shorthand = fullReference ? null : revision;
            if (shorthand is not null)
            {
                if (!CanUseBranchShorthand(gitDirectory, commonDirectory, packed, shorthand)) return false;
                revision = "refs/heads/" + shorthand;
            }
            var headPath = Path.Combine(gitDirectory, "HEAD");
            var packedPath = Path.Combine(commonDirectory, "packed-refs");
            if (Locked(headPath) || Locked(packedPath)) return false;
            var head = ReadBranchMetadataLine(headPath);
            string? id;
            if (revision == "HEAD" && ValidId(head, idLength)) id = head;
            else
            {
                var reference = revision;
                if (revision == "HEAD")
                {
                    const string prefix = "ref: ";
                    if (head is null || !head.StartsWith(prefix, StringComparison.Ordinal)) return false;
                    reference = head[prefix.Length..];
                }
                if (!IsFullReference(reference) ||
                    !TryProbeLooseRef(commonDirectory, reference, out var exists, out var refPath) ||
                    Locked(refPath)) return false;
                if (exists)
                {
                    id = ReadBranchMetadataLine(refPath);
                    if (!ValidId(id, idLength) || ReadBranchMetadataLine(refPath) != id) return false;
                }
                else
                {
                    var matches = packed.Where(entry => MatchesRef(entry.Name, reference)).ToArray();
                    if (matches.Length != 1 || matches[0].Name != reference) return false;
                    id = matches[0].Id;
                    // A loose writer takes precedence over the packed value, including malformed content.
                    if (!TryProbeLooseRef(commonDirectory, reference, out exists, out _) || exists) return false;
                }
                if (Locked(refPath)) return false;
            }
            if (!ValidId(id, idLength) || Locked(headPath) ||
                ReadBranchMetadataLine(headPath) != head ||
                !TryLocateRefStore(directory, environment, out var finalGit, out var finalCommon) ||
                finalGit != gitDirectory || finalCommon != commonDirectory ||
                !TryReadSupportedRefs(commonDirectory, idLength, out var reread) || !packed.SequenceEqual(reread) ||
                shorthand is not null && !CanUseBranchShorthand(finalGit, finalCommon, packed, shorthand) ||
                fullReference && !AlternativesAbsent(finalGit, finalCommon, packed, revision,
                    includeBranch: true, includeExact: false)) return false;
            objectId = id!;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool TryReadSymbolicHead(string directory, Func<string, string?> environment,
        bool shortName, out string? name)
    {
        name = null;
        if (!TryReadHead(directory, environment, out var head)) return false;
        if (head.Reference is null) return true;
        if (!shortName)
        {
            name = head.Reference;
            return true;
        }

        var branch = head.Reference["refs/heads/".Length..];
        if (!AlternativesAbsent(head.GitDirectory, head.CommonDirectory, head.Packed, branch, includeBranch: false))
            return false;
        name = branch;
        return true;
    }

    internal static bool TryConfirmUnbornHead(string directory, Func<string, string?> environment) =>
        TryReadHead(directory, environment, out var head) && head.Reference is not null && !head.TargetExists &&
        AlternativesAbsent(head.GitDirectory, head.CommonDirectory, head.Packed, "HEAD", includeBranch: true, includeExact: false);

    private readonly record struct Head(string GitDirectory, string CommonDirectory, List<(string Id, string Name)> Packed,
        string? Reference, bool TargetExists);

    private static bool TryReadHead(string directory, Func<string, string?> environment, out Head head)
    {
        head = default;
        if (HasRefEnvironmentOverride(environment) ||
            !TryLocateRefStore(directory, environment, out var gitDirectory, out var commonDirectory) ||
            !HasConclusiveWorkTreeConfig(Path.Combine(commonDirectory, "config"), out var idLength) ||
            !TryReadSupportedRefs(commonDirectory, idLength, out var packed)) return false;

        var path = Path.Combine(gitDirectory, "HEAD");
        if (Locked(path)) return false;
        var line = ReadBranchMetadataLine(path);
        string? reference = null;
        var exists = false;
        if (!ValidId(line, idLength))
        {
            if (line is null || !line.StartsWith("ref: ", StringComparison.Ordinal)) return false;
            reference = line[5..];
            if (!IsFullBranchRef(reference) || !TryProbeLooseRef(commonDirectory, reference, out exists, out var refPath) ||
                Locked(refPath) || exists && !ValidId(ReadBranchMetadataLine(refPath), idLength)) return false;
            if (!exists)
            {
                var matches = packed.Where(entry => MatchesRef(entry.Name, reference)).ToArray();
                if (matches.Length > 1 || matches.Length == 1 && matches[0].Name != reference) return false;
                if (!TryProbeLooseRef(commonDirectory, reference, out var nowLoose, out _) || nowLoose ||
                    !TryReadSupportedRefs(commonDirectory, idLength, out var reread) || !packed.SequenceEqual(reread)) return false;
                exists = matches.Length == 1;
            }
        }
        if (Locked(path) || ReadBranchMetadataLine(path) != line) return false;
        head = new Head(gitDirectory, commonDirectory, packed, reference, exists);
        return true;
    }

    private static bool HasRefEnvironmentOverride(Func<string, string?> environment) =>
        GitPathQuery.RefusingEnvironmentVariables.Any(name => environment(name) is not null) ||
        environment("GIT_REPLACE_REF_BASE") is not null || environment("GIT_NO_REPLACE_OBJECTS") is not null;

    private static bool TryReadSupportedRefs(string commonDirectory, int idLength, out List<(string Id, string Name)> packed)
    {
        packed = [];
        return !Locked(Path.Combine(commonDirectory, "packed-refs")) &&
            !WorkTreeMetadataEntryExists(Path.Combine(commonDirectory, "refs", "replace")) &&
            TryReadPackedRefs(commonDirectory, out packed) && packed.All(entry => ValidId(entry.Id, idLength) &&
                !entry.Name.StartsWith("refs/replace/", OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }

    // Peel only a proved loose commit. Packed objects, tags, replacements and ambiguous
    // shorthand stay with Git; no object or ref value is cached across invocations.
    private static bool TryResolveCommitExpression(string directory, string revision,
        Func<string, string?> environment, out string objectId)
    {
        objectId = string.Empty;
        var tree = revision.EndsWith("^{tree}", StringComparison.Ordinal);
        var basis = revision[..^(tree ? 7 : 9)];
        if (basis.IndexOfAny(['^', '~', ':', '@']) >= 0) return false;
        if (!TryLocateRefStore(directory, environment, out var gitDirectory, out var commonDirectory) ||
            !HasConclusiveWorkTreeConfig(Path.Combine(commonDirectory, "config"), out var idLength)) return false;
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
            if (IsBranchObjectId(basis)) return false;
            if (!TryResolve(directory, basis, out commit, environment)) return false;
        }
        // A tree is already peeled. Git accepts <tree-id>^{tree}, which is common when
        // validating stored train receipts. Never reinterpret a tree as a commit.
        if (tree && TryReadLooseObject(commonDirectory, commit, "tree", out _))
        {
            objectId = commit;
            return true;
        }
        if (!TryReadLooseObject(commonDirectory, commit, "commit", out var contents)) return false;
        // A valid commit begins with its tree. Do not interpret any other revision syntax.
        var lineEnd = Array.IndexOf(contents, (byte)'\n');
        if (lineEnd != 5 + idLength || !contents.AsSpan(0, 5).SequenceEqual("tree "u8)) return false;
        var treeId = Encoding.ASCII.GetString(contents, 5, idLength);
        if (!ValidId(treeId, idLength) || !HasOrdinaryCommitHeaders(contents.AsSpan(lineEnd + 1), idLength)) return false;
        if (!tree) { objectId = commit; return true; }
        if (!TryReadLooseObject(commonDirectory, treeId, "tree", out _)) return false;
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

    private static bool CanUseBranchShorthand(string gitDirectory, string commonDirectory,
        List<(string Id, string Name)> packed, string name)
        => IsFullBranchRef("refs/heads/" + name) && !name.All(Uri.IsHexDigit) &&
            AlternativesAbsent(gitDirectory, commonDirectory, packed, name, includeBranch: false);

    private static bool AlternativesAbsent(string gitDirectory, string commonDirectory,
        List<(string Id, string Name)> packed, string name, bool includeBranch, bool includeExact = true)
    {
        // Git's DWIM precedence includes pseudo refs, tags and remote refs. A branch
        // shorthand is safe only when every competing name is absent in both stores.
        var alternatives = new List<string> { "refs/" + name, "refs/tags/" + name,
            "refs/remotes/" + name, "refs/remotes/" + name + "/HEAD" };
        if (includeExact) alternatives.Add(name);
        if (includeBranch) alternatives.Add("refs/heads/" + name);
        foreach (var alternative in alternatives)
        {
            if (!TryProbeLooseRef(commonDirectory, alternative, out var exists, out var path) || exists || Locked(path) ||
                packed.Any(entry => MatchesRef(entry.Name, alternative))) return false;
            if (gitDirectory != commonDirectory &&
                (!TryProbeLooseRef(gitDirectory, alternative, out exists, out path) || exists || Locked(path)))
                return false;
        }
        return true;
    }

    private static bool TryReadLooseObject(string commonDirectory, string id, string type, out byte[] contents) =>
        TryReadLooseObjectInStore(Path.Combine(commonDirectory, "objects"), id, type, 1_048_576, out contents);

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

    // Keep non-ASCII lookup names on Git's revision path without rejecting them in shared ref metadata.
    private static bool IsFullBranchRef(string revision)
    {
        const string prefix = "refs/heads/";
        if (!revision.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var branch = revision[prefix.Length..];
        return IsBranchRefName(branch) && branch.All(char.IsAscii) && !HasDescribeObjectSuffix(branch) &&
            (!OperatingSystem.IsWindows() || !branch.Split('/').Any(IsAmbiguousWindowsRefComponent));
    }

    private static bool IsFullReference(string revision)
        // These namespaces live in the common store, including for linked worktrees.
        // Worktree-private ref namespaces need their own location proof and stay with Git.
        => (revision.StartsWith("refs/heads/", StringComparison.Ordinal) ||
            revision.StartsWith("refs/tags/", StringComparison.Ordinal)) && IsBranchRefName(revision) &&
            revision.All(char.IsAscii) && !HasDescribeObjectSuffix(revision) &&
            (!OperatingSystem.IsWindows() || !revision.Split('/').Any(IsAmbiguousWindowsRefComponent));

    private static bool MatchesRef(string name, string candidate) => name.Equals(candidate,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool Locked(string path) => WorkTreeMetadataEntryExists(path + ".lock");

    // The existing syntax guard accepts either hash length and uppercase. Positive answers also
    // require the repository's declared format and git's canonical lowercase ref representation.
    private static bool ValidId(string? id, int length)
        => id is not null && IsBranchObjectId(id) && id.Length == length && !id.Any(char.IsAsciiLetterUpper) &&
            id.Any(character => character != '0');
}
