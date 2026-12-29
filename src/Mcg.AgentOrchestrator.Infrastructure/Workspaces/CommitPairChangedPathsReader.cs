using System.Collections.Immutable;
using System.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class CommitPairChangedPathsReader
{
    internal static CommitPairReadMemo.Answer<ImmutableArray<string>>? ReadForMemo(
        string directory, string from, string to)
    {
        var paths = TryRead(directory, from, to, CommitPairRenameHandling.Default,
            CommitPairListingFormat.Newline, out var decline);
        if (paths is not null)
        {
            // Match the memo's TrimEntries and RemoveEmptyEntries for newline listings.
            return new(paths.Select(path => path.Trim()).Where(path => path.Length > 0).ToImmutableArray(), null);
        }

        GitLaunchWindowCensus.NotifyTreeContentFallback();
        InProcessCommitAncestry.Record(decline is CommitPairDecline.RevisionNotCommit or CommitPairDecline.UnreadableTree
            ? InProcessCommitAncestry.Decline.ObjectNotFound
            : InProcessCommitAncestry.Decline.UnsupportedObjectFormat);
        return null;
    }

    internal static (string[]? Paths, GitCli.GitResult? Git, CommitPairDecline? Decline) ReadOrLaunch(
        string directory, string from, string? to, CommitPairRenameHandling renames,
        CommitPairListingFormat format, Func<GitCli.GitResult> launch,
        CommitPairPathFilter filter = CommitPairPathFilter.All)
    {
        var decline = (CommitPairDecline?)CommitPairDecline.RevisionNotCommit;
        if (!string.IsNullOrEmpty(from) && !string.IsNullOrEmpty(to) &&
            TryRead(directory, from, to, renames, format, out decline, filter) is { } paths)
            return (paths, null, null);

        GitLaunchWindowCensus.NotifyTreeContentFallback();
        return (null, launch(), decline);
    }

    internal static string[]? TryRead(string directory, string from, string to,
        CommitPairRenameHandling renames, CommitPairListingFormat format, out CommitPairDecline? decline,
        CommitPairPathFilter filter = CommitPairPathFilter.All)
    {
        decline = CommitPairDecline.RevisionNotCommit;
        try
        {
            if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to) ||
                !GitRefFileResolver.TryResolve(directory, from + "^{commit}", out var left) ||
                !GitRefFileResolver.TryResolve(directory, to + "^{commit}", out var right))
                return null;

            decline = CommitPairDecline.UnreadableTree;
            if (!GitRevisionReader.TryLocateRefStore(directory, Environment.GetEnvironmentVariable, out _, out var common))
                return null;

            var objects = new MergeTrainGitObjectReader(common);
            using var reader = new GoalBranchObjectReader(directory, objects.Read);
            var entries = GoalBranchTreeContentDetector.DiffTrees(reader,
                reader.ReadCommitTree(left), reader.ReadCommitTree(right));
            var added = false;
            var removed = false;
            foreach (var entry in entries)
            {
                if (entry.OldMode == "160000" || entry.NewMode == "160000")
                {
                    decline = CommitPairDecline.Gitlink;
                    return null;
                }
                if (entry.OldMode == "120000" || entry.NewMode == "120000")
                {
                    decline = CommitPairDecline.Symlink;
                    return null;
                }
                if (format == CommitPairListingFormat.Newline &&
                    entry.Path.Any(c => c is < ' ' or > '~' or '"' or '\\'))
                {
                    decline = CommitPairDecline.NewlineQuoting;
                    return null;
                }
                added |= entry.OldMode == "000000";
                removed |= entry.NewMode == "000000";
            }

            if (renames == CommitPairRenameHandling.Default && added && removed)
            {
                decline = CommitPairDecline.RenameDetectionRequired;
                return null;
            }

            // UTF-16 ordinal order differs from byte order for supplementary characters.
            var paths = entries.Where(entry => filter == CommitPairPathFilter.All || entry.OldMode == "000000")
                .Select(entry => entry.Path)
                .OrderBy(path => Encoding.UTF8.GetBytes(path),
                    Comparer<byte[]>.Create((a, b) => a.AsSpan().SequenceCompareTo(b))).ToArray();
            decline = null;
            return paths;
        }
        catch (InvalidDataException ex) when (ex.Message == "Invalid Git diff path.")
        {
            decline = CommitPairDecline.UnsupportedPathEncoding;
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}
