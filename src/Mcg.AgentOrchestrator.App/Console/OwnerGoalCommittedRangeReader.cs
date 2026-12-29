using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal static class OwnerGoalCommittedRangeReader
{
    internal static string? ReadMergeBase(string repository, string integrationBranch, string candidate)
    {
        if (string.IsNullOrWhiteSpace(integrationBranch) || !OwnerGoalSummarySectionReader.FullRevision(candidate))
            return null;
        return Read<string?>(repository, $"refs/heads/{integrationBranch}", candidate, null,
            (reader, main, head) => reader.FindUniqueMergeBase(main, head));
    }

    internal static CommittedGoalChanges ReadCommittedRange(string repository, string basis, string candidate)
    {
        var unavailable = new CommittedGoalChanges(false, [], 0, "changed files unavailable");
        return Read(repository, basis, candidate, unavailable, (reader, left, right) =>
        {
            var entries = GoalBranchTreeContentDetector.DiffTrees(reader,
                reader.ReadCommitTree(left), reader.ReadCommitTree(right));
            if (entries.Any(entry => entry.OldMode is "160000" or "120000" ||
                entry.NewMode is "160000" or "120000" || entry.Path.Any(c => c > 127)))
                return unavailable;

            // For ASCII paths ordinal order is identical to Git's byte order.
            var lines = entries.OrderBy(entry => entry.Path, StringComparer.Ordinal).Take(100)
                .Select(entry => (entry.OldMode, entry.NewMode) switch
                {
                    ("000000", _) => "A " + entry.Path,
                    (_, "000000") => "D " + entry.Path,
                    _ => "M " + entry.Path
                })
                .ToArray();
            return new CommittedGoalChanges(true, lines, entries.Count);
        });
    }

    private static T Read<T>(string repository, string basis, string candidate, T unavailable,
        Func<GoalBranchObjectReader, string, string, T> read)
    {
        try
        {
            if (string.IsNullOrEmpty(basis) || string.IsNullOrEmpty(candidate) ||
                !GitRefFileResolver.TryResolve(repository, basis + "^{commit}", out var left) ||
                !GitRefFileResolver.TryResolve(repository, candidate + "^{commit}", out var right) ||
                !GitRevisionReader.TryLocateRefStore(repository, Environment.GetEnvironmentVariable, out _, out var common))
                return unavailable;

            var objects = new MergeTrainGitObjectReader(common);
            using var reader = new GoalBranchObjectReader(repository, objects.Read);
            return read(reader, left, right);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            return unavailable;
        }
    }
}
