using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AcceptanceArtifactOwnerBackfill
{
    internal readonly record struct Result(
        int Published, int AlreadyRecorded, int AmbiguousDeclared, int Undeclared, int Failed);

    internal static Result Run(
        string goalDirectory,
        string goalId,
        IReadOnlyCollection<RetentionAttemptIdentity> attempts,
        IEnumerable<string> artifactPaths,
        Action<string, string>? commit = null)
    {
        var ownerRecords = new AcceptanceArtifactOwnerRecord.ReadScope(goalDirectory, goalId);
        var published = 0;
        var alreadyRecorded = 0;
        var ambiguousDeclared = 0;
        var undeclared = 0;
        var failed = 0;
        foreach (var path in artifactPaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(path);
            if (AcceptanceArtifactOwnerRecord.IsCommittedPath(path) ||
                name.EndsWith(".attempt.json", StringComparison.OrdinalIgnoreCase) ||
                (name.StartsWith(".artifact-owner-", StringComparison.OrdinalIgnoreCase) &&
                 name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)))
                continue;

            try
            {
                if (ownerRecords.HasCommittedRecords(path))
                {
                    alreadyRecorded++;
                    continue;
                }

                var declaringAttempts = attempts
                    .Where(attempt => attempt.DeclaredPaths is { Count: > 0 } &&
                        EvidenceRetentionPolicy.OwnsPath(attempt, path, out _))
                    .Take(2)
                    .ToArray();
                if (declaringAttempts.Length == 0)
                {
                    undeclared++;
                    continue;
                }
                if (declaringAttempts.Length > 1)
                {
                    ambiguousDeclared++;
                    continue;
                }

                AcceptanceArtifactOwnerRecord.Publish(
                    new AcceptanceArtifactOwnerRecord.Owner(goalId, declaringAttempts[0].AttemptId, goalDirectory),
                    path, commit);
                published++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }

        return new Result(published, alreadyRecorded, ambiguousDeclared, undeclared, failed);
    }
}
