using System.Globalization;
using System.Text;
using Mcg.AgentOrchestrator.Infrastructure;
using static InProcessGitFunnel;
using static InProcessGitRepositoryStateCauses;
using static WorkerDispatchTestsSeededRepositoryFactory;

internal static class InProcessGitShowReadForms
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const int MaximumBlobBytes = 4096;
    private const int MaximumLooseObjectBytes = 1_048_576;

    internal static bool TryPlan(FixtureRepositoryWriter writer, IReadOnlyList<string> args,
        out string output, out string error, out string shape, out int exit)
    {
        output = error = shape = "";
        exit = 0;
        if (args[0] == "show-ref")
        {
            var quiet = args.Count == 4 && args[2] == "--quiet";
            if ((args.Count != 3 && !quiet) || args[1] != "--verify" ||
                !TryVerifyRef(writer, args[^1], quiet, out output, out error, out exit))
                return false;
            shape = "show-ref-verify";
            return true;
        }

        if (args.Count == 2)
        {
            if (!TryShowBlob(writer, args[1], out output, out error, out exit)) return false;
            shape = "show-blob";
            return true;
        }

        if (args.Count == 5 && args[1] == "-s" && args[2] == "--format=%cI" && args[4] == "--")
        {
            if (!TryShowCommitDate(writer, args[3], out output)) return false;
            shape = "show-commit-date";
            return true;
        }

        return Refuse(ShowArguments);
    }

    private static bool TryVerifyRef(FixtureRepositoryWriter writer, string reference, bool quiet,
        out string output, out string error, out int exit)
    {
        output = error = "";
        exit = 0;
        if (!reference.StartsWith("refs/heads/", StringComparison.Ordinal) ||
            reference.Any(char.IsControl) || !FixtureRepositoryWriter.SafeFixturePath(reference))
            return false;
        FixtureRepositoryWriter.ValidateRef(reference);
        if (!GitRevisionReader.TryProbeLooseRef(writer.CommonDirectory, reference, out var exists, out var path) ||
            GitRevisionReader.WorkTreeMetadataEntryExists(path + ".lock"))
            return false;

        if (!exists)
        {
            var diagnostic = quiet ? "" : $"fatal: '{reference}' - not a valid ref\n";
            if (GitProbeResult.BoundDiagnostic(diagnostic) != diagnostic) return false;
            error = diagnostic;
            exit = quiet ? 1 : 128;
            return true;
        }

        var id = GitRevisionReader.ReadBranchMetadataLine(path);
        if (id is null || !TryReadObject(writer, id, "commit", out _)) return false;
        var line = quiet ? "" : $"{id} {reference}\n";
        if (GitProbeResult.BoundDiagnostic(line) != line) return false;
        output = line;
        return true;
    }

    private static bool TryShowBlob(FixtureRepositoryWriter writer, string operand,
        out string output, out string error, out int exit)
    {
        output = error = "";
        exit = 0;
        // No revision expression accepted by the resolver can contain a colon.
        var separator = operand.IndexOf(':');
        if (separator <= 0) return Refuse(ShowArguments);
        var revision = operand[..separator];
        var path = operand[(separator + 1)..];
        if (path.Any(char.IsControl) || !FixtureRepositoryWriter.SafeFixturePath(path))
            return Refuse(UnsupportedTreePath);
        if (!TryReadCommit(writer, revision, out var commit)) return Refuse(UnreadableShowCommit);
        if (!TryFindBlob(writer, commit, path, out var blobId)) return Refuse(UnreadableShowTree);

        if (blobId is null)
        {
            var diagnostic = GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(writer.Root, path))
                ? $"fatal: path '{path}' exists on disk, but not in '{revision}'\n"
                : $"fatal: path '{path}' does not exist in '{revision}'\n";
            if (GitProbeResult.BoundDiagnostic(diagnostic) != diagnostic) return Refuse(ShowDiagnosticTooLong);
            error = diagnostic;
            exit = 128;
            return true;
        }

        byte[] blob;
        try
        {
            if (!TryReadObject(writer, blobId, "blob", out blob)) return Refuse(UnreadableShowBlob);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Refuse(UnreadableShowBlob);
        }

        if (blob.Length > MaximumBlobBytes) return Refuse(ShowBlobTooLarge);
        if (blob.Contains((byte)0)) return Refuse(BinaryShowBlob);
        output = StrictUtf8.GetString(blob);
        return true;
    }

    private static bool TryFindBlob(FixtureRepositoryWriter writer, byte[] commit, string path, out string? blobId)
    {
        blobId = null;
        var headerEnd = Array.IndexOf(commit, (byte)'\n');
        if (headerEnd != 45 || !commit.AsSpan().StartsWith("tree "u8)) return false;
        var treeId = Encoding.ASCII.GetString(commit, 5, 40);
        var parts = path.Split('/');
        for (var index = 0; index < parts.Length; index++)
        {
            if (!TryReadObject(writer, treeId, "tree", out var tree)) return false;
            var entries = FixtureRepositoryWriter.ReadTreeEntries(tree)
                .Where(entry => entry.Name == parts[index]).Take(2).ToArray();
            if (entries.Length == 0) return true;
            if (entries.Length != 1) return false;
            var (mode, _, id) = entries[0];
            if (index == parts.Length - 1)
            {
                if (mode != "100644") return false;
                blobId = id;
                return true;
            }
            if (mode != "40000") return false;
            treeId = id;
        }
        return false;
    }

    private static bool TryShowCommitDate(FixtureRepositoryWriter writer, string revision, out string output)
    {
        output = "";
        if (!TryReadCommit(writer, revision, out var commit)) return Refuse(UnreadableShowCommit);
        var end = commit.AsSpan().IndexOf("\n\n"u8);
        if (end < 0) return Refuse(UnsupportedShowCommitDate);
        var committers = StrictUtf8.GetString(commit, 0, end).Split('\n')
            .Where(line => line.StartsWith("committer ", StringComparison.Ordinal)).Take(2).ToArray();
        if (committers.Length != 1) return Refuse(UnsupportedShowCommitDate);
        var committer = committers[0];
        var identityEnd = committer.LastIndexOf("> ", StringComparison.Ordinal);
        if (identityEnd < 0) return Refuse(UnsupportedShowCommitDate);
        var date = committer[(identityEnd + 2)..].Split(' ');
        if (date.Length != 2 || !long.TryParse(date[0], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return Refuse(UnsupportedShowCommitDate);
        var zone = date[1];
        if (zone.Length != 5 || zone[0] is not ('+' or '-') || !zone[1..].All(char.IsAsciiDigit))
            return Refuse(UnsupportedShowCommitDate);
        var hours = int.Parse(zone.AsSpan(1, 2), CultureInfo.InvariantCulture);
        var minutes = int.Parse(zone.AsSpan(3, 2), CultureInfo.InvariantCulture);
        // Git versions differ between Z and +00:00 for the same zero-offset commit.
        if (minutes >= 60 || hours == 0 && minutes == 0) return Refuse(UnsupportedShowCommitDate);
        var offset = new TimeSpan(hours, minutes, 0);
        var timestamp = DateTimeOffset.FromUnixTimeSeconds(seconds).ToOffset(zone[0] == '-' ? -offset : offset);
        output = timestamp.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture) + "\n";
        return true;
    }

    private static bool TryReadCommit(FixtureRepositoryWriter writer, string revision, out byte[] commit)
    {
        commit = [];
        if (revision.Length == 0 || revision.StartsWith('-') || revision.StartsWith("refs/tags/", StringComparison.Ordinal))
            return false;
        // Full ref names (including HEAD) also need the resolver's DWIM ambiguity check.
        const string commitSuffix = "^{commit}";
        var basis = revision.EndsWith(commitSuffix, StringComparison.Ordinal) ? revision[..^commitSuffix.Length] : revision;
        if ((basis == "HEAD" || basis.StartsWith("refs/heads/", StringComparison.Ordinal)) &&
            !GitRefFileResolver.TryResolveFullReference(writer.Root, basis, out _, _ => null))
            return false;
        return GitRefFileResolver.TryResolve(writer.Root, revision, out var id, _ => null) &&
            TryReadObject(writer, id, "commit", out commit);
    }

    private static bool TryReadObject(FixtureRepositoryWriter writer, string id, string type, out byte[] contents)
    {
        contents = [];
        return id.Length == 40 && id.All(char.IsAsciiHexDigitLower) &&
            GitRefFileResolver.TryReadLooseObjectInStore(Path.Combine(writer.CommonDirectory, "objects"),
                id, type, MaximumLooseObjectBytes, out contents);
    }
}
