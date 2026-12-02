using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class EscapedFailureLedger(SqliteRunEventStore events)
{
    internal const string EventType = "acceptance.escaped-failure";
    private const int SqliteUniqueConstraint = 2067;
    private const int PageSize = 5000;
    private const string UnreadableEntryMessage = "Escaped failure ledger entry is unreadable.";

    internal sealed record Entry(string GoalId, string TestIdentity, string LandingCommit, string MissId, DateTimeOffset RecordedAt);

    internal static string EntryId(string goalId, string testIdentity) =>
        $"escaped-failure:{Uri.EscapeDataString(goalId)}:{testIdentity}";

    internal async Task<bool> RecordAsync(string goalId, string testIdentity, string landingCommit, string missId, DateTimeOffset now)
    {
        var eventId = EntryId(goalId, testIdentity);
        if (await events.ReadByEventIdAsync(eventId).ConfigureAwait(false) is not null)
            return false;

        var entry = new Entry(goalId, testIdentity, landingCommit, missId, now);
        try
        {
            // Key the indexed lookup by operation so these entries stay out of per-goal run-event feeds.
            await events.AppendAsync(new(EventType, null, goalId, "escaped", testIdentity,
                JsonSerializer.Serialize(entry), now, eventId)).ConfigureAwait(false);
            return true;
        }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == SqliteUniqueConstraint)
        {
            // Another writer can append the same event between the lookup and the insert.
            if (await events.ReadByEventIdAsync(eventId).ConfigureAwait(false) is not null)
                return false;
            throw;
        }
    }

    internal async Task RecordMissAsync(SelectedExecutionBackstopMissRecord miss, DateTimeOffset now)
    {
        foreach (var goalId in miss.GoalIds)
        {
            foreach (var testIdentity in miss.FailingTests)
                await RecordAsync(goalId, testIdentity, miss.CoveredToCommit, miss.Id, now).ConfigureAwait(false);
        }
    }

    internal async Task<IReadOnlyList<Entry>> ReadEntriesAsync(string goalId)
    {
        ArgumentNullException.ThrowIfNull(goalId);
        var entries = new List<Entry>();
        long afterSequence = 0;
        while (true)
        {
            var page = await events.ReadByTypeSinceAsync(EventType, operation: goalId, afterSequence: afterSequence,
                maxCount: PageSize).ConfigureAwait(false);
            foreach (var row in page)
            {
                try
                {
                    entries.Add((row.PayloadJson is { } payload ? JsonSerializer.Deserialize<Entry>(payload) : null)
                        ?? throw new InvalidDataException(UnreadableEntryMessage));
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException(UnreadableEntryMessage, ex);
                }
            }

            if (page.Count < PageSize)
                return entries;
            afterSequence = page[^1].Sequence;
        }
    }

    internal async Task<int> CountAsync(string goalId) =>
        (await ReadEntriesAsync(goalId).ConfigureAwait(false)).Count;
}
