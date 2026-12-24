using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record RevertedLandingRefilePayload(
    string RevertedGoalPrefix,
    string FailedLandingCommit,
    string RevertCommit,
    IReadOnlyList<string> ReusableCommits);

internal static class RevertedLandingRefileIntent
{
    internal static string KeyFor(string failedCommit) =>
        $"{OperatorIntentVerbs.RevertedLandingRefile}:{failedCommit.Trim().ToLowerInvariant()}";

    internal static OperatorIntentRecord Enqueue(
        SqliteOperatorIntentStore store, RevertedLandingRefilePayload payload, DateTimeOffset now)
    {
        var key = KeyFor(payload.FailedLandingCommit);
        if (ReadExisting(store, key) is { } existing)
            return existing;

        var intent = new OperatorIntentRecord(Guid.NewGuid().ToString("N"), key,
            OperatorIntentVerbs.RevertedLandingRefile, OperatorIntentScopes.Workspace, null,
            JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [], "conductor-supervisor",
            "activation-revert", "local-process", now, ActorKind: OperatorActorKind.Agent);
        try
        {
            return store.EnqueueAsync(intent).GetAwaiter().GetResult();
        }
        catch (InvalidOperationException)
        {
            // A different payload may have won the unique key between the read and insert.
            if (ReadExisting(store, key) is { } winner && winner.PayloadJson != intent.PayloadJson)
                return winner;
            throw;
        }
    }

    private static OperatorIntentRecord? ReadExisting(SqliteOperatorIntentStore store, string key)
    {
        var existing = store.GetByIdempotencyKeyAsync(key).GetAwaiter().GetResult();
        if (existing is not null &&
            (existing.Verb != OperatorIntentVerbs.RevertedLandingRefile || existing.GoalId != OperatorIntentScopes.Workspace))
            throw new InvalidOperationException($"Re-file intent key {key} is already in use.");
        return existing;
    }
}
