using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record BoardFillDraftRound(string Id, string BacklogItemId, DateTimeOffset ItemUpdatedAt,
    DateTimeOffset? ItemNewestNoteAt, string? MainHead, string? Outcome, string? DraftPath, string? ReceiptPath,
    IReadOnlyList<AuthorBriefDraftCheck> Checks, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    string? Failure = null, bool Reported = false, BoardFillDraftAssessment? Assessment = null,
    IReadOnlyList<BoardFillFilingAttempt>? Filings = null, bool StaleHead = false,
    string? FailureKind = null, string? HoldReason = null, IReadOnlyList<string>? HeldPaths = null,
    bool HoldStartReported = false, DateTimeOffset? HoldReleasedAt = null, bool HoldReleaseReported = false,
    bool? RevisionAttempted = null, IReadOnlyList<string>? FirstPassFailingReasons = null,
    string? DraftRejection = null, string? SelectedForEpicId = null, string SelectionReason = "priority")
{
    internal DateTimeOffset ChangeStamp => ItemNewestNoteAt is { } note && note > ItemUpdatedAt ? note : ItemUpdatedAt;
}

// Only this service's rounds live here. Reads do not create a file or change a schema.
internal sealed partial class ConductorBoardFillDraftStore(string path)
{
    internal string DatabasePath => path;

    internal static string DefaultPath(OrchestratorWorkspace workspace) => Path.Combine(workspace.OrchestratorDirectory, "board-fill.db");

    internal void Assess(string id, BoardFillDraftAssessment assessment, bool? revisionAttempted = null,
        IReadOnlyList<string>? firstPassFailingReasons = null) => Update(id, current =>
        current.Outcome is not null && current.Assessment is null ? current with
        {
            Assessment = assessment, RevisionAttempted = revisionAttempted, FirstPassFailingReasons = firstPassFailingReasons
        } :
        throw new InvalidOperationException("Cannot assess an unfinished or already assessed board-fill round."));

    internal IReadOnlyList<BoardFillDraftRound> ReadAll(bool newestFirst = false)
    {
        if (!File.Exists(path)) return [];
        using var connection = OpenRead();
        using var command = CreateRoundRead(connection, newestFirst);
        using var reader = command.ExecuteReader();
        var rounds = new List<BoardFillDraftRound>();
        while (reader.Read()) rounds.Add(DecodeRound(reader.GetString(1)));
        return rounds;
    }

    internal SqliteConnection OpenRead() => Open(readOnly: true);

    internal static SqliteCommand CreateRoundRead(SqliteConnection connection, bool newestFirst = false)
    {
        var command = connection.CreateCommand();
        command.CommandText = newestFirst
            ? "SELECT rowid, payload FROM board_fill_rounds ORDER BY rowid DESC"
            : "SELECT rowid, payload FROM board_fill_rounds ORDER BY round_id";
        return command;
    }

    internal static BoardFillDraftRound DecodeRound(string payload) =>
        JsonSerializer.Deserialize<BoardFillDraftRound>(payload)
        ?? throw new InvalidDataException("Invalid board-fill round.");

    internal BoardFillDraftRound Begin(BacklogItem item, DateTimeOffset now,
        string? epicId = null, string why = "priority")
    {
        var round = new BoardFillDraftRound(Guid.NewGuid().ToString("N"), item.Id, item.UpdatedAt,
            item.Notes.Count == 0 ? null : item.Notes.Max(note => note.CreatedAt),
            null, null, null, null, [], now, null, SelectedForEpicId: epicId, SelectionReason: why);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO board_fill_rounds(round_id, payload) VALUES($id, $payload)";
        command.Parameters.AddWithValue("$id", round.Id);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(round));
        command.ExecuteNonQuery();
        return round;
    }

    internal void Finish(BoardFillDraftRound round, AuthorBriefDraftOutcome outcome, DateTimeOffset now)
    {
        if (outcome.Kind is not ("draft" or "stale" or "failed" or "held"))
            throw new InvalidOperationException($"Invalid board-fill outcome '{outcome.Kind}'.");
        Update(round.Id, current => current.Outcome is null ? current with
        {
            MainHead = outcome.MainHead, Outcome = outcome.Kind, DraftPath = outcome.DraftPath,
            ReceiptPath = outcome.ReceiptPath, Checks = outcome.Checks, FinishedAt = now, Failure = outcome.Failure,
            FailureKind = outcome.FailureKind,
            DraftRejection = outcome.DraftRejection,
            HoldReason = outcome.TrackedEdits is null ? null : AuthorDraftTrackedEdits.Reason,
            HeldPaths = outcome.TrackedEdits?.Paths
        } : throw new InvalidOperationException("Board-fill round is already finished."));
    }

    internal void MarkReported(string id) => Update(id, current =>
        current.Outcome is not null ? current with { Reported = true } :
        throw new InvalidOperationException("Cannot report an unfinished board-fill round."));

    internal int StartedOnUtcDay(DateTimeOffset now) =>
        BoardFillDailyAllowance.Count(ReadAll(), now);

    internal void MarkHoldStartReported(string id) => Update(id, current => current with { HoldStartReported = true });

    internal void ReleaseHold(string id, DateTimeOffset now) => Update(id, current =>
        current with { HoldReleasedAt = current.HoldReleasedAt ?? now });

    internal void MarkHoldReleaseReported(string id) => Update(id, current => current with { HoldReleaseReported = true });

    internal IReadOnlySet<string> AlreadyDrafted(IReadOnlyList<BacklogItem> items, string? currentMainHead = null) =>
        AlreadyDrafted(items, currentMainHead, ReadAll(newestFirst: true));

    internal static HashSet<string> AlreadyDrafted(IReadOnlyList<BacklogItem> items, string? currentMainHead,
        IReadOnlyList<BoardFillDraftRound> newestFirst) =>
        AlreadyDrafted(items, currentMainHead, new BoardFillItemRoundHistory().Build(newestFirst.Reverse().ToArray()));

    internal static HashSet<string> AlreadyDrafted(IReadOnlyList<BacklogItem> items, string? currentMainHead,
        BoardFillItemRoundHistory.Snapshot history)
    {
        return items.Where(item => history.ForItem(item.Id) is { } rounds &&
            (rounds.Any(round => QualifiesAsDrafted(round, item)) ||
             BoardFillStaleItemRule.Excludes(rounds.Peek(), item, currentMainHead)))
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
    }

    internal static bool QualifiesAsDrafted(BoardFillDraftRound round, BacklogItem item) =>
        round.Outcome == "draft" &&
        round.ChangeStamp >= BoardFillReadyItemSelector.ChangeStamp(item) &&
        round.Filings?.FirstOrDefault(attempt => attempt.Terminal) is not
            { Result: "refused", Reason: "not-fileable:dependency-changed" } &&
        !BoardFillUnfileableDraftRounds.Releases(round);

    private void Update(string id, Func<BoardFillDraftRound, BoardFillDraftRound> change)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT payload FROM board_fill_rounds WHERE round_id=$id";
        command.Parameters.AddWithValue("$id", id);
        var current = DecodeRound((string?)command.ExecuteScalar()
            ?? throw new InvalidOperationException("Board-fill round does not exist."));
        command.CommandText = "UPDATE board_fill_rounds SET payload=$payload WHERE round_id=$id";
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(change(current)));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private SqliteConnection Open(bool readOnly = false)
    {
        if (!readOnly)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            BoardFillStoreSetup.Setup(path);
        }
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate, Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }
}
