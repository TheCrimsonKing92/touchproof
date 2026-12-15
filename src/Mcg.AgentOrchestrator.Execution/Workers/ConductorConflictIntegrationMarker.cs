using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

// A conductor-owned reference to one pending retry, validated against live git state.
internal static class ConductorConflictIntegrationMarker
{
    private sealed record Marker(string TaskId, DateTimeOffset? RetryAt, string OriginalHead, string MainSha,
        RetryCause? PendingRetryCause = null, bool RetryCauseRecorded = false);

    internal static void Write(TaskSpec task, string worktree, string originalHead, string mainSha)
    {
        var marker = new Marker(task.Id.Value, task.LatestRetryAt, originalHead, mainSha,
            task.PendingRetryCause == RetryCause.Unknown ? null : task.PendingRetryCause, RetryCauseRecorded: true);
        File.WriteAllText(MarkerPath(worktree), JsonSerializer.Serialize(marker));
    }

    internal static bool Admits(TaskSpec task, string worktree) =>
        MatchesMarker(task, worktree, marker => marker.RetryAt == task.LatestRetryAt &&
            task.PendingRetryCause == (marker.PendingRetryCause ??
                (marker.RetryCauseRecorded ? RetryCause.Unknown : RetryCause.MainDriftConflict)));

    // The caller binds the current retry to a journaled admission for the original marker.
    internal static bool AdmitsBlockerRetry(TaskSpec task, string worktree, DateTimeOffset? originalRetryAt,
        string originalHead, string mainSha) =>
        task.PendingRetryCause == RetryCause.MainDriftConflict &&
        MatchesMarker(task, worktree, marker => marker.RetryAt == originalRetryAt &&
            marker.OriginalHead == originalHead && marker.MainSha == mainSha);

    private static bool MatchesMarker(TaskSpec task, string worktree, Func<Marker, bool> matchesAttempt)
    {
        if (task.RequiredRole != AgentRole.Developer)
            return false;
        try
        {
            var marker = JsonSerializer.Deserialize<Marker>(File.ReadAllText(MarkerPath(worktree)));
            return marker is not null && marker.TaskId == task.Id.Value && matchesAttempt(marker) &&
                Matches(worktree, "HEAD", marker.OriginalHead) && Matches(worktree, "MERGE_HEAD", marker.MainSha);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { return false; }
    }

    internal static void Remove(string worktree) => File.Delete(MarkerPath(worktree));

    internal static bool TryReadRecordedHeads(string worktree, out string originalHead, out string mainSha)
    {
        originalHead = mainSha = string.Empty;
        try
        {
            // Avoid launching git for ordinary rounds with no integration marker.
            var root = Path.GetFullPath(worktree);
            var gitDirectory = Path.Combine(root, ".git");
            if (File.Exists(gitDirectory))
            {
                var reference = File.ReadAllText(gitDirectory).Trim();
                if (!reference.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                    return false;
                gitDirectory = Path.GetFullPath(reference["gitdir:".Length..].Trim(), root);
            }
            if (!File.Exists(Path.Combine(gitDirectory, "mcg-conductor-integration.json")))
                return false;
            var marker = JsonSerializer.Deserialize<Marker>(File.ReadAllText(MarkerPath(worktree)));
            if (marker is null || string.IsNullOrWhiteSpace(marker.OriginalHead) || string.IsNullOrWhiteSpace(marker.MainSha))
                return false;
            originalHead = marker.OriginalHead;
            mainSha = marker.MainSha;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { return false; }
    }

    private static bool Matches(string worktree, string reference, string expected)
    {
        var result = GitCli.Run(worktree, "rev-parse", "--verify", reference);
        return result.Succeeded && !result.DrainTimedOut && result.Output.Trim() == expected;
    }

    private static string MarkerPath(string worktree)
    {
        var result = GitCli.Run(worktree, "rev-parse", "--git-path", "mcg-conductor-integration.json");
        if (!result.Succeeded || result.DrainTimedOut || string.IsNullOrWhiteSpace(result.Output))
            throw new InvalidOperationException("Could not locate conductor integration marker: " + result.Error);
        return Path.GetFullPath(result.Output.Trim(), worktree);
    }
}
