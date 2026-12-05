using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AcceptanceArtifactOwnerBackfill
{
    internal readonly record struct Result(
        int Published, int AlreadyRecorded, int AmbiguousDeclared, int Undeclared, int Failed);

    internal readonly record struct CategoryTotal(int Files, long AllocatedBytes)
    {
        internal CategoryTotal AddFile(long allocatedBytes) => new(Files + 1, AllocatedBytes + allocatedBytes);

        public static CategoryTotal operator +(CategoryTotal left, CategoryTotal right) =>
            new(left.Files + right.Files, left.AllocatedBytes + right.AllocatedBytes);
    }

    internal readonly record struct ConflictingRecord(string Path, long AllocatedBytes);

    internal sealed record Outcome(
        CategoryTotal Published,
        CategoryTotal AlreadyRecorded,
        CategoryTotal AmbiguousDeclared,
        CategoryTotal Undeclared,
        CategoryTotal Failed,
        IReadOnlyList<ConflictingRecord> ConflictingRecords)
    {
        internal Result Counts => new(
            Published.Files, AlreadyRecorded.Files, AmbiguousDeclared.Files, Undeclared.Files, Failed.Files);

        internal CategoryTotal Attributable => Published + AlreadyRecorded;
        internal CategoryTotal Unattributable => AmbiguousDeclared + Undeclared + Failed;
        internal CategoryTotal Inventory => Attributable + Unattributable;
    }

    private const long AllocationUnit = 4096;

    internal static long AllocatedBytes(long length) =>
        length == 0 ? 0 : checked(((length - 1) / AllocationUnit + 1) * AllocationUnit);

    internal static Result Run(
        string goalDirectory,
        string goalId,
        IReadOnlyCollection<RetentionAttemptIdentity> attempts,
        IEnumerable<string> artifactPaths,
        Action<string, string>? commit = null) =>
        RunInventory(goalDirectory, goalId, attempts, artifactPaths, commit).Counts;

    internal static Outcome RunInventory(
        string goalDirectory,
        string goalId,
        IReadOnlyCollection<RetentionAttemptIdentity> attempts,
        IEnumerable<string> artifactPaths,
        Action<string, string>? commit = null)
    {
        var ownerRecords = new AcceptanceArtifactOwnerRecord.ReadScope(goalDirectory, goalId);
        CategoryTotal published = default;
        CategoryTotal alreadyRecorded = default;
        CategoryTotal ambiguousDeclared = default;
        CategoryTotal undeclared = default;
        CategoryTotal failed = default;
        var conflictingRecords = new List<ConflictingRecord>();
        foreach (var path in artifactPaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(path);
            if (AcceptanceArtifactOwnerRecord.IsCommittedPath(path) ||
                name.EndsWith(".attempt.json", StringComparison.OrdinalIgnoreCase) ||
                (name.StartsWith(".artifact-owner-", StringComparison.OrdinalIgnoreCase) &&
                 name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)))
                continue;

            long allocated = 0;
            try
            {
                allocated = AllocatedBytes(new FileInfo(path).Length);
                if (ownerRecords.HasCommittedRecords(path))
                {
                    if (ownerRecords.Read(path).RecordFault == AcceptanceArtifactOwnerRecord.Fault.Conflicting)
                        conflictingRecords.Add(new ConflictingRecord(path, allocated));
                    alreadyRecorded = alreadyRecorded.AddFile(allocated);
                    continue;
                }

                var declaringAttempts = attempts
                    .Where(attempt => attempt.DeclaredPaths is { Count: > 0 } &&
                        EvidenceRetentionPolicy.OwnsPath(attempt, path, out _))
                    .Take(2)
                    .ToArray();
                if (declaringAttempts.Length == 0)
                {
                    undeclared = undeclared.AddFile(allocated);
                    continue;
                }
                if (declaringAttempts.Length > 1)
                {
                    ambiguousDeclared = ambiguousDeclared.AddFile(allocated);
                    continue;
                }

                AcceptanceArtifactOwnerRecord.Publish(
                    new AcceptanceArtifactOwnerRecord.Owner(goalId, declaringAttempts[0].AttemptId, goalDirectory),
                    path, commit);
                published = published.AddFile(allocated);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed = failed.AddFile(allocated);
            }
        }

        return new Outcome(published, alreadyRecorded, ambiguousDeclared, undeclared, failed,
            conflictingRecords.OrderBy(record => record.Path, StringComparer.Ordinal).ToArray());
    }
}
